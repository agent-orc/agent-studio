using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Diagnostics;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.Pipeline;
using AgentStudio.Management;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// The management API on one shared host (AGT-3416). The tests that need a
/// host configured their own way are in <see cref="ManagementApiOwnHostTests"/>,
/// the provider sign-in tests in <see cref="ManagementProviderAuthTests"/>.
/// </summary>
public sealed class ManagementApiTests : IClassFixture<ManagementApiTests.Host>
{
    private readonly Host _host;
    private readonly string _root;
    private readonly string _backups;

    public ManagementApiTests(Host host)
    {
        _host = host;
        _host.Reset();
        _root = host.Folders.Root;
        _backups = host.Folders.Backups;
    }

    /// <summary>The management host with its default configuration.</summary>
    public sealed class Host : ManagementTestHost
    {
        protected override void ConfigureHost(IWebHostBuilder builder) => Configure(builder, Folders);
    }

    [Fact]
    public async Task StatusAndCommands_RequireActor_AndLeaveDurableAudit()
    {
        using var client = _host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/management/status")).StatusCode);

        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/management/status");
        Assert.Equal("healthy", status.GetProperty("health").GetProperty("state").GetString());
        Assert.True(status.GetProperty("health").GetProperty("live").GetBoolean());
        Assert.Contains(status.GetProperty("statistics").GetProperty("state").GetString(), new[] { "pending", "ready" });
        Assert.Equal(JsonValueKind.Null, status.GetProperty("store").GetProperty("eventCount").ValueKind);

        const string key = "maintenance-test-key";
        var request = new { kind = "maintenance-enter", dryRun = false, confirmation = "maintenance-enter", idempotencyKey = key, reason = "test rehearsal" };
        var first = await client.PostAsJsonAsync("/api/v1/management/commands", request);
        first.EnsureSuccessStatusCode();
        var firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();
        var second = await client.PostAsJsonAsync("/api/v1/management/commands", request);
        second.EnsureSuccessStatusCode();
        var secondBody = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(firstBody.GetProperty("commandId").GetString(), secondBody.GetProperty("commandId").GetString());
        Assert.True(File.Exists(Path.Combine(_root, ".audit", "management.jsonl")));
        var audit = File.ReadLines(Path.Combine(_root, ".audit", "management.jsonl")).ToArray();
        Assert.Equal(2, audit.Length);
        Assert.Contains("\"outcome\":\"started\"", audit[0]);
        Assert.Contains("\"outcome\":\"completed\"", audit[1]);
    }

    [Fact]
    public async Task RemoteHosts_ReturnsTheLatestRunnerCapabilitySnapshot()
    {
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var registry = _host.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        const string runnerId = "agent-runner-capability-snapshot";
        const string instanceId = "agent-runner-host:2498";
        registry.Register(
            runnerId,
            new Contract.RegisterRunnerRequest(
                "Agent Runner Snapshot",
                "agent-runner-host",
                instanceId,
                "1.2.3",
                Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor],
                BootstrapMaxParallelism: 6));
        registry.AdvertiseCapabilities(
            runnerId,
            new Contract.CapabilityAdvertisementRequest(
                runnerId,
                instanceId,
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                DateTime.UtcNow,
                180,
                1,
                [
                    new Contract.AdvertisedCapabilityDto(
                        Contract.CapabilityProtocol.CliExecution("claude"),
                        "cli-execution",
                        "ready",
                        "available",
                        "/usr/bin/claude"),
                    new Contract.AdvertisedCapabilityDto(
                        Contract.CapabilityProtocol.ProviderAuthentication("claude"),
                        "provider-auth",
                        "ready",
                        Identity: "claude"),
                ]));
        registry.ReportCapabilityFailure(
            runnerId,
            new Contract.CapabilityFailureRequest(
                runnerId,
                instanceId,
                Contract.CapabilityProtocol.ProviderAuthentication("claude"),
                "ProviderUnauthorized",
                "Claude login is unavailable for the coding service user.",
                DateTime.UtcNow,
                "snapshot-provider-auth-failure"));

        using var response = await client.GetAsync("/api/v1/management/remote-hosts");

        response.EnsureSuccessStatusCode();
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? string.Empty);
        var snapshots = await response.Content.ReadFromJsonAsync<
            IReadOnlyList<Contract.RunnerCapabilitySnapshotDto>>();
        var snapshot = Assert.Single(snapshots!);
        Assert.Equal(runnerId, snapshot.RunnerId);
        Assert.Equal(instanceId, snapshot.InstanceId);
        Assert.Equal(6, snapshot.RoleMaxParallelism);
        Assert.Contains(
            snapshot.Capabilities,
            capability => capability.Key == "cli-execution:claude"
                          && capability.AdvertisedStatus == "ready"
                          && capability.IsFresh
                          && capability.Identity == "/usr/bin/claude");
        Assert.Contains(
            snapshot.Capabilities,
            capability => capability.Key == "provider-auth:claude"
                          && capability.AdvertisedStatus == "ready"
                          && capability.HealthState == Contract.CapabilityHealthStates.Draining
                          && capability.ConsecutiveFailures == 1
                          && capability.FirstFailureAt is not null
                          && capability.CooldownUntil == DateTime.MaxValue);

        var expiresAt = DateTime.UtcNow.AddDays(10);
        registry.AdvertiseCapabilities(
            runnerId,
            new Contract.CapabilityAdvertisementRequest(
                runnerId,
                instanceId,
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                DateTime.UtcNow,
                180,
                2,
                [
                    new Contract.AdvertisedCapabilityDto(
                        Contract.CapabilityProtocol.CliExecution("claude"),
                        "cli-execution"),
                    new Contract.AdvertisedCapabilityDto(
                        Contract.CapabilityProtocol.ProviderAuthentication("claude"),
                        "provider-auth",
                        "ready",
                        Signal: "credentials-expiring",
                        ExpiresAt: expiresAt),
                ]));

        var recovered = Assert.Single(registry.ListCapabilitySnapshots());
        var recoveredAuth = Assert.Single(
            recovered.Capabilities,
            capability => capability.Key == "provider-auth:claude");
        Assert.Equal(Contract.CapabilityHealthStates.Healthy, recoveredAuth.HealthState);
        Assert.Equal(0, recoveredAuth.ConsecutiveFailures);
        Assert.Equal("credentials-expiring", recoveredAuth.Signal);
        Assert.Equal(expiresAt, recoveredAuth.ExpiresAt);
        Assert.Contains(
            recoveredAuth.RecoveryHistory,
            item => item.FromState == Contract.CapabilityHealthStates.Draining
                    && item.ToState == Contract.CapabilityHealthStates.Healthy);
    }

    [Fact]
    public void RunnerLinkPolicy_CoversHeartbeatLateExitPauseAndBackoff()
    {
        Assert.Equal(RunnerLinkStates.Up, RunnerLinkPolicy.Decide("connecting", false, true, true, false, false).State);
        Assert.True(RunnerLinkPolicy.Decide("up", false, true, false, true, false).Probe);
        Assert.True(RunnerLinkPolicy.Decide("connecting", false, true, false, true, false).Probe);
        Assert.True(RunnerLinkPolicy.Decide("connecting", false, false, false, true, false).Recover);
        Assert.True(RunnerLinkPolicy.Decide("reconnecting", false, false, false, true, true).Start);
        Assert.Equal(RunnerLinkStates.Paused, RunnerLinkPolicy.Decide("up", true, true, true, false, false).State);
    }

    [Fact]
    public void RunnerLinkCleanupCommand_IsBoundedAndRestrictsOwner()
    {
        var options = new RunnerLinkOptions("host", "ssh-reverse", "runner", 15031, 5031, [], 90,
            [5, 10, 30, 60, 120], "ssh", _root);
        var arguments = LinkSupervisor.CleanupCommand(options);
        Assert.Contains("BatchMode=yes", arguments);
        Assert.Contains("ConnectTimeout=5", arguments);
        var remote = arguments[^1];
        Assert.StartsWith("timeout 4s sh -c ", remote);
        Assert.Contains("ss -H -ltnp", remote);
        Assert.Contains("endpoint=127.0.0.1:$port", remote);
        Assert.Contains("[ \"$owner_uid\" = \"$self_uid\" ]", remote);
        Assert.Contains("[ \"$command\" = sshd ]", remote);
        Assert.Contains("kill -KILL", remote);
    }

    [Theory]
    [InlineData(0, "Remote listener cleanup succeeded.")]
    [InlineData(1, "Remote listener remains held.")]
    [InlineData(124, "Cleanup command timed out: timeout 4s")]
    [InlineData(255, "Cleanup SSH transport failed (exit 255)")]
    public void RunnerLinkCleanup_ClassifiesExitCodes(int exit, string expected)
    {
        var detail = RunnerLinkPolicy.ProbeDetail(exit, "listener-cleanup", "timeout 4s sh -c 'inspect'", "", "");
        Assert.Contains(expected, detail);
        Assert.Equal("no-route", RunnerLinkPolicy.Transport(255, "ssh: No route to host"));
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task RunnerLinkChild_IsSilentRedirectedAndTerminatedWithItsOwner()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The portable fake executable fixture uses the Linux sleep binary.");
        if (!OperatingSystem.IsLinux()) return;
        var directory = Path.Combine(_root, "fake-ssh");
        Directory.CreateDirectory(directory);
        var executable = Path.Combine(directory, "ssh");
        File.Copy("/bin/sleep", executable);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = new SshCommand(executable, ["30"], Path.Combine(directory, "link.log"));
        var start = RunnerLinkProcessLauncher.BuildStartInfo(command);
        Assert.True(start.CreateNoWindow);
        Assert.False(start.UseShellExecute);
        Assert.True(start.RedirectStandardOutput);
        Assert.True(start.RedirectStandardError);

        using var launcher = new RunnerLinkProcessLauncher();
        var child = launcher.Start(command);
        Assert.False(child.HasExited);
        await child.TerminateAsync(CancellationToken.None);
        Assert.True(child.HasExited);
        await child.DisposeAsync();
    }

    [Fact]
    public async Task RestoreVerification_RejectsValidArchiveWhoseCreationChecksumChanged()
    {
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        (await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "backup-create", dryRun = false, confirmation = "backup-create", idempotencyKey = "tamper-backup-key"
        })).EnsureSuccessStatusCode();

        var archivePath = Assert.Single(Directory.GetFiles(_backups, "studio-backup-*" + BackupCatalog.ArchiveSuffix));
        var bytes = File.ReadAllBytes(archivePath);
        bytes[^1] ^= 0x5a;
        File.WriteAllBytes(archivePath, bytes);

        var verify = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "restore-verify", dryRun = false, confirmation = "restore-verify", idempotencyKey = "tamper-restore-key"
        });
        verify.EnsureSuccessStatusCode();
        var body = await verify.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, body.GetProperty("affected").GetInt32());
        Assert.Contains("restore verification failed", body.GetProperty("summary").GetString());
        var overview = await client.GetFromJsonAsync<JsonElement>("/api/v1/management/backups");
        Assert.Contains(overview.GetProperty("warnings").EnumerateArray(),
            warning => warning.GetProperty("code").GetString() == "verification-failed");
    }

    [Fact]
    public async Task MigrationProjection_IsDurableAndControlsReadiness()
    {
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var migrations = _host.Services.GetRequiredService<MigrationStateStore>();

        migrations.Begin("schema-regression", "Applying schema regression fixture.");
        var running = await client.GetFromJsonAsync<JsonElement>("/api/v1/management/status");
        Assert.False(running.GetProperty("health").GetProperty("ready").GetBoolean());
        Assert.Equal("maintenance", running.GetProperty("health").GetProperty("state").GetString());
        Assert.Contains("migration-running", running.GetProperty("health").GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));

        migrations.Fail("schema-regression", "fixture failed");
        var failed = await client.GetFromJsonAsync<JsonElement>("/api/v1/management/status");
        Assert.Equal("degraded", failed.GetProperty("health").GetProperty("state").GetString());
        Assert.Equal("failed", failed.GetProperty("migrations")[0].GetProperty("state").GetString());

        migrations.Complete("schema-regression");
        var recovered = await client.GetFromJsonAsync<JsonElement>("/api/v1/management/status");
        Assert.True(recovered.GetProperty("health").GetProperty("ready").GetBoolean());
    }

    [Fact]
    public async Task ConflictingHeaderAndBodyIdempotencyKeys_AreRejectedBeforeAudit()
    {
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/management/commands")
        {
            Content = JsonContent.Create(new
            {
                kind = "archive-sweep", dryRun = true, idempotencyKey = "body-key",
            }),
        };
        request.Headers.Add("Idempotency-Key", "header-key");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.False(File.Exists(Path.Combine(_root, ".audit", "management.jsonl")));
    }

    [Fact]
    public async Task ArchiveSweep_SkipsAndReportsEveryUnintegratedCompletedCard()
    {
        foreach (var id in new[] { "blocked-one", "blocked-two" })
        {
            var folder = Path.Combine(_root, TaskStates.Completed, id);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
            {
                id, title = id, state = TaskStates.Completed,
                projectName = "Management Test", requiresIntegration = true,
            }));
            File.WriteAllText(Path.Combine(folder, "status.md"), "Result: delivered.\n");
        }
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var response = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "archive-sweep", dryRun = false, confirmation = "archive-sweep",
            idempotencyKey = "blocked-archive-sweep",
        });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, result.GetProperty("affected").GetInt32());
        var blocked = result.GetProperty("detail").GetProperty("blocked")
            .EnumerateArray().Select(item => item.GetProperty("taskKey").GetString()).ToArray();
        Assert.Equal(2, blocked.Length);
        Assert.Contains(blocked, key => key?.EndsWith("blocked-one", StringComparison.Ordinal) == true);
        Assert.Contains(blocked, key => key?.EndsWith("blocked-two", StringComparison.Ordinal) == true);
        Assert.All(new[] { "blocked-one", "blocked-two" }, id =>
            Assert.True(Directory.Exists(Path.Combine(_root, TaskStates.Completed, id))));
    }

    [Fact]
    public async Task WhitespacePaddedOwnerCommand_IsRejectedForOperatorBeforeAudit()
    {
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

        var response = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = " runner-credential-rotate ",
            dryRun = true,
            idempotencyKey = "padded-owner-command-key",
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("owner-required", body.GetProperty("error").GetString());
        Assert.False(File.Exists(Path.Combine(_root, ".audit", "management.jsonl")));
    }

    [Fact]
    public async Task BackupRetention_BelowTheConfiguredCount_NeedsTheOwner_AndEveryRunIsAudited()
    {
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var backups = _host.Services.GetRequiredService<StudioBackupService>();
        var fallback = await backups.CreateAsync("test", CancellationToken.None);
        Assert.Equal("verified", (await backups.VerifyAsync(fallback.Id, "test", CancellationToken.None)).Outcome);
        var surplus = await backups.CreateAsync("test", CancellationToken.None);
        var newest = await backups.CreateAsync("test", CancellationToken.None);
        var audit = _host.Services.GetRequiredService<AgentStudio.Security.ControlPlaneAuditLog>();
        AgentStudio.Security.ControlPlaneAuditEntry Newest()
            => audit.ReadNewest(entry => entry.Stream == AgentStudio.Security.ControlPlaneAuditStreams.Backup, 1).Single();

        var refused = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "backup-retention", dryRun = false, confirmation = "backup-retention",
            idempotencyKey = "retention-below-configured", retentionCount = 1,
        });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("owner-required", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        var denied = Newest();
        Assert.Equal((BackupAudit.Retention, BackupAudit.Denied, DefaultClientIdentity.Id),
            (denied.Operation, denied.Outcome, denied.Actor));
        Assert.Equal(1, denied.Details!.Value.GetProperty("facts").GetProperty("keep").GetInt32());

        // A preview deletes nothing, and the configured count stays open to operators.
        var preview = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "backup-retention", dryRun = true, idempotencyKey = "retention-preview-below", retentionCount = 1,
        });
        preview.EnsureSuccessStatusCode();
        var previewBody = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, previewBody.GetProperty("matched").GetInt32());
        Assert.Equal(0, previewBody.GetProperty("affected").GetInt32());
        Assert.Contains($"restore-verified fallback {fallback.Id}", previewBody.GetProperty("summary").GetString());
        Assert.Equal([newest.Id, surplus.Id, fallback.Id], backups.List().Select(record => record.Id));

        var configured = backups.Options.RetentionCount;
        (await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "backup-retention", dryRun = false, confirmation = "backup-retention",
            idempotencyKey = "retention-at-configured", retentionCount = configured,
        })).EnsureSuccessStatusCode();
        Assert.Equal((BackupAudit.Retention, BackupAudit.Succeeded, DefaultClientIdentity.Id),
            (Newest().Operation, Newest().Outcome, Newest().Actor));

        var owner = _host.Services.GetRequiredService<ManagementService>().Execute(
            new ManagementCommandRequest("backup-retention", DryRun: false, Confirmation: "backup-retention",
                IdempotencyKey: "owner-retention-below", RetentionCount: 1),
            "usr_owner", AgentStudio.Security.StudioRoles.Owner, "");
        Assert.Equal("completed", owner.State);
        Assert.Equal(previewBody.GetProperty("matched").GetInt32(), owner.Affected);
        Assert.Contains($"restore-verified fallback {fallback.Id}", owner.Summary);
        Assert.Equal([newest.Id, fallback.Id], backups.List().Select(record => record.Id));
        Assert.Equal((BackupAudit.Retention, BackupAudit.Succeeded, "usr_owner"),
            (Newest().Operation, Newest().Outcome, Newest().Actor));
    }

    [Fact]
    public async Task ReusedIdempotencyKey_WithDifferentPayload_IsRejected()
    {
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        const string key = "retention-payload-key";

        var first = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "backup-retention", dryRun = true, idempotencyKey = key, retentionCount = 2,
        });
        first.EnsureSuccessStatusCode();

        var conflicting = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "backup-retention", dryRun = true, idempotencyKey = key, retentionCount = 3,
        });
        Assert.Equal(HttpStatusCode.Conflict, conflicting.StatusCode);
        var body = await conflicting.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("idempotency-key-conflict", body.GetProperty("error").GetString());

        var audit = File.ReadLines(Path.Combine(_root, ".audit", "management.jsonl")).ToArray();
        Assert.Equal(2, audit.Length);
        Assert.All(audit, row => Assert.Contains("requestFingerprint", row));
    }

    [Fact]
    public async Task MaintenanceMode_RefusesOrdinaryMutations_ButManagementRemainsAvailable()
    {
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await EnterMaintenance(client, "maintenance-admission-key");

        var blocked = await client.PostAsJsonAsync("/api/tasks", new { id = "blocked-in-maintenance" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/management/status");
        Assert.Equal("maintenance", status.GetProperty("maintenance").GetProperty("mode").GetString());
    }

    [Fact]
    public async Task RecoveryConsole_IsServerHosted_AndNamesServiceManagerBoundary()
    {
        using var client = _host.CreateClient();
        var html = await client.GetStringAsync("/recovery");
        Assert.Contains("Task Server bootstrap and recovery", html);
        Assert.Contains("service manager owns process start and restart", html);
        Assert.Contains("/api/v1/management/status", html);
    }

    /// <summary>
    /// The management host of every class in this file: the workspace is the
    /// only watch path, and the backups and backend logs sit beside it. The
    /// startup migration and bus seed run; all other hosted services are removed.
    /// The optional arguments are the configurations the
    /// tests of <see cref="ManagementApiOwnHostTests"/> each need.
    /// </summary>
    internal static void Configure(
        IWebHostBuilder builder,
        ManagementTestFolders folders,
        string environment = "Test",
        IProviderAuthProvisioner? provisioner = null,
        bool runnerLinks = false,
        IRunnerLinkProcessLauncher? launcher = null,
        StableReleaseIdentity? stableRelease = null,
        TimeProvider? timeProvider = null,
        string? connectivityManifest = null,
        ManagementStatisticsCache? statisticsCache = null)
    {
        builder.UseEnvironment(environment);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = folders.Root,
            ["Management:BackupDirectory"] = folders.Backups,
            ["Backup:KeyFile"] = folders.BackupKey,
            ["Backup:Sources:workspace:Path"] = folders.Root,
            ["Logging:BackendFile:LogDirectory"] = folders.Logs,
            ["WatchPaths:0:Name"] = "Management Test",
            ["WatchPaths:0:Path"] = folders.Root,
            ["WatchPaths:0:RootPath"] = folders.Root,
            ["Supervisor:StuckResumeWindowMinutes"] = "0",
            ["CodexModels:WarmupOnBoot"] = "false",
            ["RunnerLinks:0:Enabled"] = runnerLinks ? "true" : "false",
            ["RunnerLinks:0:RunnerId"] = "agent-runner-01",
            ["RunnerLinks:0:Kind"] = "ssh-reverse",
            ["RunnerLinks:0:SshTarget"] = "agent-runner",
            ["RunnerLinks:0:RemotePort"] = "15031",
            ["RunnerLinks:0:LocalPort"] = "5031",
            ["RunnerLinks:0:HeartbeatTimeoutSeconds"] = "90",
            ["RunnerLinks:0:ExtraForwards:0"] = "5031:127.0.0.1:5031",
            ["RunnerLinks:0:ExtraForwards:1"] = "4011:localhost:4011",
            ["RunnerLinks:0:BackoffSeconds:0"] = "5",
            ["RunnerLinks:0:BackoffSeconds:1"] = "10",
            ["RunnerLinks:0:BackoffSeconds:2"] = "30",
            ["RunnerLinks:0:BackoffSeconds:3"] = "60",
            ["RunnerLinks:0:BackoffSeconds:4"] = "120",
            [ConnectivityManifestLoader.ManifestPathKey] = connectivityManifest,
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.AddHostedService<AgentStudio.ProjectChat.ProjectChatStartupService>();
            services.AddHostedService<AgentStudio.Bus.AgentMessageBusSeedHostedService>();
            if (statisticsCache is not null) services.AddSingleton(statisticsCache);
            if (stableRelease is not null)
            {
                services.RemoveAll<BuildIdentity>();
                services.AddSingleton(BuildIdentityFixture(stableRelease));
                services.RemoveAll<StableReleaseIdentity>();
                services.AddSingleton(stableRelease);
            }
            if (timeProvider is not null)
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(timeProvider);
            }
            if (provisioner is not null)
            {
                services.RemoveAll<IProviderAuthProvisioner>();
                services.AddSingleton(provisioner);
            }
            if (runnerLinks || launcher is not null || connectivityManifest is not null)
            {
                services.RemoveAll<IRunnerLinkProcessLauncher>();
                services.AddSingleton<IRunnerLinkProcessLauncher>(launcher ?? new FakeLinkProcessLauncher());
            }
        });
    }

    private static BuildIdentity BuildIdentityFixture(StableReleaseIdentity stable) => new(
        1,
        "Agent Studio",
        stable.BuiltAt is null ? "untagged" : $"v{stable.Version}",
        stable.Version,
        stable.Commit ?? "unknown",
        stable.BuiltAt is null,
        stable.BuiltAt,
        stable.BuiltAt is null ? "unverified" : "sha256-stable",
        new ReleaseArtifactIdentity(
            "CodingAgentRunner", stable.Version, stable.BuiltAt is null ? "untagged" : $"v{stable.Version}",
            stable.Commit ?? "unknown", stable.BuiltAt is null ? "unverified" : "sha256-runner"),
        new ReleaseArtifactIdentity(
            "coding-agent-chat", stable.Version, stable.BuiltAt is null ? "untagged" : $"v{stable.Version}",
            stable.Commit ?? "unknown", stable.BuiltAt is null ? "unverified" : "sha256-chat"),
        Legacy: stable.BuiltAt is null);

    internal static async Task EnterMaintenance(HttpClient client, string key)
    {
        var response = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "maintenance-enter", dryRun = false,
            confirmation = "maintenance-enter", idempotencyKey = key,
        });
        response.EnsureSuccessStatusCode();
    }
}

/// <summary>
/// A management host for the classes of this file (AGT-3416). Between tests
/// it removes what the management commands of a test leave in the workspace,
/// so the next test sees the workspace a fresh host saw.
/// </summary>
public abstract class ManagementTestHost : SharedTestHost
{
    protected ManagementTestHost() : base("agent-studio-server-data-") => Folders = ManagementTestFolders.Create(Root);

    internal ManagementTestFolders Folders { get; }

    public virtual void Reset() => Folders.ResetManagementState();

    /// <summary>
    /// A client for the host. No watcher runs here, so the task index is
    /// rescanned first and the first request sees the cards the test wrote,
    /// as the boot scan of a per-test host did.
    /// </summary>
    public HttpClient CreateClient()
    {
        Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        return Factory.CreateClient();
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        Folders.Delete();
    }
}

/// <summary>The workspace, backup and log folders one management host is configured with.</summary>
internal sealed class ManagementTestFolders
{
    private ManagementTestFolders(string root)
    {
        Root = root;
        Backups = root + "-backups";
        Logs = root + "-logs";
        Keys = root + "-keys";
    }

    public string Root { get; }
    public string Backups { get; }
    public string Logs { get; }
    public string Keys { get; }
    public string BackupKey => Path.Combine(Keys, "backup.key");

    public static ManagementTestFolders Create(string root)
    {
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(root, state));
        Directory.CreateDirectory(Path.Combine(root, ".metadata"));
        File.WriteAllText(Path.Combine(root, ".metadata", "server-evidence.jsonl"), "{}\n");
        var folders = new ManagementTestFolders(root);
        if (!File.Exists(folders.BackupKey)) AgentStudio.Management.BackupKey.Create(folders.BackupKey);
        return folders;
    }

    /// <summary>
    /// Empties the lanes and removes the management audit, the maintenance
    /// and migration state, the last backup failure and the backups. The
    /// management service reads each of them from disk on every request.
    /// </summary>
    public void ResetManagementState()
    {
        foreach (var state in TaskStates.All)
            foreach (var entry in Directory.EnumerateFileSystemEntries(Path.Combine(Root, state)))
                DeleteEntry(entry);
        DeleteEntry(Path.Combine(Root, ".audit"));
        foreach (var file in new[] { "management-state.json", "migrations.json", "last-backup-failure.txt" })
            DeleteEntry(Path.Combine(Root, ".metadata", file));
        DeleteEntry(Backups);
    }

    public void Delete()
    {
        try { Directory.Delete(Root, true); } catch (Exception ex) { SilentCatch.Note(ex, "Management test root cleanup"); }
        try { Directory.Delete(Backups, true); } catch (Exception ex) { SilentCatch.Note(ex, "Management test backup cleanup"); }
        try { Directory.Delete(Logs, true); } catch (Exception ex) { SilentCatch.Note(ex, "Management test log cleanup"); }
        try { Directory.Delete(Keys, true); } catch (Exception ex) { SilentCatch.Note(ex, "Management test key cleanup"); }
    }

    private static void DeleteEntry(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
    }
}

/// <summary>
/// Provider sign-in provisioning on a shared management host whose
/// provisioner records the request it was handed. The recording is cleared
/// before each test.
/// </summary>
public sealed class ManagementProviderAuthTests : IClassFixture<ManagementProviderAuthTests.Host>
{
    private readonly Host _host;

    public ManagementProviderAuthTests(Host host)
    {
        _host = host;
        _host.Reset();
    }

    /// <summary>The management host with a recording provider sign-in provisioner.</summary>
    public sealed class Host : ManagementTestHost
    {
        internal RecordingProviderAuthProvisioner Provisioner { get; } = new();

        protected override void ConfigureHost(IWebHostBuilder builder)
            => ManagementApiTests.Configure(builder, Folders, provisioner: Provisioner);

        public override void Reset()
        {
            base.Reset();
            Provisioner.Clear();
        }
    }

    [Fact]
    public async Task ProviderAuthProvisioning_RequiresOperator_AndDoesNotEchoTheSecret()
    {
        const string secret = "sk-ant-oat01-provider-secret-fixture";
        var provisioner = _host.Provisioner;
        using var client = _host.CreateClient();
        var request = new ProviderAuthProvisioningRequest(
            "agent@runner-01",
            "agent-runner-01",
            "CLAUDE_CODE_OAUTH_TOKEN",
            secret);

        var denied = await client.PostAsJsonAsync(
            "/api/v1/management/remote-hosts/provider-auth",
            request);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Null(provisioner.LastRequest);

        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var accepted = await client.PostAsJsonAsync(
            "/api/v1/management/remote-hosts/provider-auth",
            request);

        accepted.EnsureSuccessStatusCode();
        Assert.Equal(secret, provisioner.LastRequest?.Secret);
        var body = await accepted.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        Assert.Contains("awaiting-probe", body, StringComparison.Ordinal);
        Assert.Contains("no-store", accepted.Headers.CacheControl?.ToString() ?? "");
    }

    [Theory]
    [InlineData("runner;touch /tmp/x", "CLAUDE_CODE_OAUTH_TOKEN", "valid-provider-secret-fixture")]
    [InlineData("agent@runner", "UNSUPPORTED_TOKEN", "valid-provider-secret-fixture")]
    [InlineData("agent@runner", "ANTHROPIC_API_KEY", "secret with whitespace")]
    public async Task ProviderAuthProvisioning_RejectsUnsafeInputBeforeTransport(
        string sshTarget,
        string environmentVariable,
        string secret)
    {
        var provisioner = _host.Provisioner;
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

        var response = await client.PostAsJsonAsync(
            "/api/v1/management/remote-hosts/provider-auth",
            new ProviderAuthProvisioningRequest(
                sshTarget,
                "agent-runner-01",
                environmentVariable,
                secret));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(provisioner.LastRequest);
    }

    internal sealed class RecordingProviderAuthProvisioner : IProviderAuthProvisioner
    {
        public ProviderAuthProvisioningRequest? LastRequest { get; private set; }

        public void Clear() => LastRequest = null;

        public Task<ProviderAuthProvisioningResponse> ProvisionAsync(
            ProviderAuthProvisioningRequest request,
            AgentStudio.Management.ProviderAuthRenewalFence? fence,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new ProviderAuthProvisioningResponse(
                "claude",
                request.EnvironmentVariable,
                request.SshTarget,
                "awaiting-probe",
                "Credential installed and daemon environment verified.",
                DateTime.UtcNow,
                ["agent-runner.service"],
                true));
        }
    }
}

/// <summary>
/// The management API tests that each build the host they need: a blocked
/// statistics cache, a pinned Stable release and clock, runner links with
/// their own launcher, the Production environment, or a workspace that holds
/// a Git repository or a runner identity before the host starts.
/// </summary>
public sealed class ManagementApiOwnHostTests : IDisposable
{
    // The delivery-bounce repair compares no timestamps with now; the fixture
    // only needs a stable instant for its commit and pipeline records.
    private static readonly DateTime RepairFixtureTime = new(2026, 10, 12, 8, 0, 0, DateTimeKind.Utc);

    private static readonly DateTimeOffset HostReleaseNow = new(2026, 9, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly ManagementTestFolders _folders = ManagementTestFolders.Create(CreateServerDataDirectory());
    private readonly string _root;
    private readonly string _backups;

    public ManagementApiOwnHostTests()
    {
        _root = _folders.Root;
        _backups = _folders.Backups;
    }

    [Fact]
    public async Task StatusAndDiagnostics_ReturnLiveHealthWhileStatisticsRefreshIsBlocked()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        var cache = new ManagementStatisticsCache(() =>
        {
            Interlocked.Increment(ref scans);
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            completed.TrySetResult();
            return new ManagementStatistics(1, 1, 1, 0, 1, 0, null, [], "2026-11-01T00:00:00Z");
        });
        try
        {
            await using var factory = BuildFactory(statisticsCache: cache);
            using var client = factory.CreateClient();
            await WaitForStartupMigrationAsync(factory, client.Timeout);
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var first = await client.GetFromJsonAsync<JsonElement>("/api/v1/management/status");
            await entered.Task.WaitAsync(client.Timeout);
            var second = await client.GetFromJsonAsync<JsonElement>("/api/v1/management/status");
            var statuses = new[] { first, second };
            Assert.All(statuses, status =>
            {
                Assert.Equal("healthy", status.GetProperty("health").GetProperty("state").GetString());
                Assert.Equal("pending", status.GetProperty("statistics").GetProperty("state").GetString());
                Assert.Equal(JsonValueKind.Null, status.GetProperty("statistics").GetProperty("refreshedAt").ValueKind);
            });
            var diagnostics = await client.GetFromJsonAsync<JsonElement>("/api/v1/management/diagnostics");
            Assert.Equal("healthy", diagnostics.GetProperty("health").GetString());
            Assert.Equal(1, Volatile.Read(ref scans));
        }
        finally
        {
            release.TrySetResult();
            if (entered.Task.IsCompleted) await completed.Task.WaitAsync(TimeSpan.FromMinutes(2));
        }
    }

    /// <summary>
    /// AGT-2826: Execution Hosts reads one authoritative comparison, so the
    /// route has to name the Stable release and carry a verdict per role.
    /// </summary>
    [Fact]
    public async Task HostReleases_ReportsEveryRoleAgainstTheStableRelease()
    {
        await using var factory = BuildFactory(
            stableRelease: new StableReleaseIdentity(
                "0.3.0", "aaaaaaa1111", new DateTime(2026, 9, 11, 8, 0, 0, DateTimeKind.Utc)),
            timeProvider: new FakeTimeProvider(HostReleaseNow));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var registry = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        const string runnerId = "agent-runner-release-drift";
        const string instanceId = "agent-runner-host:2826";
        var release = new Contract.RunnerReleaseIdentityDto(
            "agt-host-20260823T060000Z-bbbbbbb",
            "0.2.7",
            "bbbbbbb2222",
            new DateTime(2026, 8, 23, 6, 0, 0, DateTimeKind.Utc));
        registry.Register(
            runnerId,
            new Contract.RegisterRunnerRequest(
                "Agent Runner Drift",
                "agent-runner-host",
                instanceId,
                release.ReleaseId,
                Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor],
                Release: release));
        registry.AdvertiseCapabilities(
            runnerId,
            new Contract.CapabilityAdvertisementRequest(
                runnerId,
                instanceId,
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                HostReleaseNow.UtcDateTime,
                180,
                1,
                [new Contract.AdvertisedCapabilityDto(
                    Contract.CapabilityProtocol.CodingExecutor,
                    "executor")],
                Release: release));

        using var response = await client.GetAsync("/api/v1/management/host-releases");

        response.EnsureSuccessStatusCode();
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? string.Empty);
        var snapshot = await response.Content.ReadFromJsonAsync<HostReleaseDriftSnapshot>();
        Assert.Equal("0.3.0", snapshot!.Stable.Version);
        Assert.Equal(HostReleaseNow.UtcDateTime, snapshot.ObservedAt);
        var entry = Assert.Single(snapshot.Hosts, host => host.RunnerId == runnerId);
        Assert.Equal("coding", entry.Role);
        Assert.Equal(release.ReleaseId, entry.Release!.ReleaseId);
        Assert.Equal("0.2.7", entry.Release.Version);
        Assert.Equal(HostReleaseDriftStates.Behind, entry.State);
        Assert.Equal(458d, entry.BehindByHours);
    }

    [Fact]
    public async Task HostReleases_LegacyStableIdentityUsesVersionWithoutInventingAnAge()
    {
        await using var factory = BuildFactory(
            stableRelease: new StableReleaseIdentity("0.3.0", null, null),
            timeProvider: new FakeTimeProvider(HostReleaseNow));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var registry = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        var release = new Contract.RunnerReleaseIdentityDto(
            "agt-host-local", "0.2.7", null, null);
        registry.Register(
            "agent-runner-legacy",
            new Contract.RegisterRunnerRequest(
                "Legacy Runner",
                "agent-runner-host",
                "agent-runner-host:legacy",
                release.ReleaseId,
                Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor],
                Release: release));
        registry.AdvertiseCapabilities(
            "agent-runner-legacy",
            new Contract.CapabilityAdvertisementRequest(
                "agent-runner-legacy",
                "agent-runner-host:legacy",
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                HostReleaseNow.UtcDateTime,
                180,
                1,
                [new Contract.AdvertisedCapabilityDto(
                    Contract.CapabilityProtocol.CodingExecutor,
                    "executor")],
                Release: release));

        var snapshot = await client.GetFromJsonAsync<HostReleaseDriftSnapshot>(
            "/api/v1/management/host-releases");

        var entry = Assert.Single(snapshot!.Hosts, host => host.RunnerId == "agent-runner-legacy");
        Assert.Equal(HostReleaseDriftStates.Behind, entry.State);
        Assert.Null(entry.BehindByHours);
        Assert.Equal(0d, entry.BehindForHours);
    }

    [Fact]
    public async Task RunnerLinks_AreAuthorizedAuditedAndOperable()
    {
        await using var factory = BuildFactory(runnerLinks: true);
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/management/links")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var links = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/management/links");
        var link = Assert.Single(links!);
        Assert.Equal("agent-runner-01", link.GetProperty("runnerId").GetString());
        foreach (var property in new[]
                 {
                     "kind", "state", "since", "lastHeartbeatAt", "lastProbe", "lastError",
                     "attempt", "nextRetryAt", "childPid", "unreachableSince",
                     "blockedBy", "remoteListenerPid", "remoteListenerAgeSeconds", "transport",
                 })
            Assert.True(link.TryGetProperty(property, out _), $"Link resource is missing '{property}'.");

        var reconnect = await client.PostAsJsonAsync("/api/v1/management/links/agent-runner-01/reconnect", new { });
        reconnect.EnsureSuccessStatusCode();
        var reconnectResource = await reconnect.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("reconnecting", reconnectResource.GetProperty("state").GetString());
        Assert.Equal("listener-cleanup", reconnectResource.GetProperty("lastProbe").GetProperty("kind").GetString());

        var paused = await client.PostAsJsonAsync("/api/v1/management/links/agent-runner-01/pause", new { });
        paused.EnsureSuccessStatusCode();
        Assert.Equal("paused", (await paused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
        var resumed = await client.PostAsJsonAsync("/api/v1/management/links/agent-runner-01/resume", new { });
        resumed.EnsureSuccessStatusCode();
        Assert.Equal("reconnecting", (await resumed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
        var audit = await File.ReadAllTextAsync(Path.Combine(_root, ".audit", "runner-links.jsonl"));
        Assert.Contains("\"action\":\"reconnect\"", audit);
        Assert.Contains("\"action\":\"pause\"", audit);
        Assert.Contains("\"action\":\"resume\"", audit);
    }

    [Fact]
    public async Task LinkSupervisor_RecoversStartsSilentlyUsesForwardsAndStopsItsChild()
    {
        var launcher = new FakeLinkProcessLauncher();
        await using var factory = BuildFactory(runnerLinks: true, launcher: launcher);
        var supervisor = factory.Services.GetRequiredService<LinkSupervisor>();

        await supervisor.ReconnectAsync("agent-runner-01", "test", CancellationToken.None);
        await supervisor.TickAsync("agent-runner-01");
        await supervisor.TickAsync("agent-runner-01");
        var connecting = Assert.Single(supervisor.Snapshot());
        Assert.Equal(RunnerLinkStates.Connecting, connecting.State);
        Assert.NotNull(connecting.ChildPid);
        var forward = Assert.Single(launcher.Commands, command => command.Arguments.Contains("-N"));
        var cleanup = Assert.Single(launcher.Commands, command => !command.Arguments.Contains("-N"));
        Assert.Contains("ss -H -ltnp", cleanup.Arguments[^1]);
        Assert.Contains("kill -KILL", cleanup.Arguments[^1]);
        Assert.Contains("ExitOnForwardFailure=yes", forward.Arguments);
        Assert.Contains("127.0.0.1:15031:127.0.0.1:5031", forward.Arguments);
        Assert.Contains("StrictHostKeyChecking=yes", forward.Arguments);
        Assert.Contains("StrictHostKeyChecking=yes", cleanup.Arguments);
        Assert.Contains("5031:127.0.0.1:5031", forward.Arguments);
        Assert.Contains("4011:localhost:4011", forward.Arguments);

        var registry = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        registry.Register("agent-runner-01", new Contract.RegisterRunnerRequest(
            "agent-runner-01", "host-01", "instance-01", "1.0", Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.CodingExecutor]));
        registry.AdvertiseCapabilities("agent-runner-01", new Contract.CapabilityAdvertisementRequest(
            "agent-runner-01", "instance-01", Contract.CapabilityProtocol.CurrentSchemaVersion,
            DateTime.UtcNow.AddMinutes(-2), 90, 1,
            [new Contract.AdvertisedCapabilityDto("cli-execution:codex", "cli-execution", "ready")]));
        await supervisor.TickAsync("agent-runner-01");
        var degraded = Assert.Single(supervisor.Snapshot());
        Assert.Equal(RunnerLinkStates.Degraded, degraded.State);
        Assert.Equal("late-heartbeat", degraded.LastProbe?.Kind);
        Assert.True(degraded.LastProbe?.Succeeded);

        registry.AdvertiseCapabilities("agent-runner-01", new Contract.CapabilityAdvertisementRequest(
            "agent-runner-01", "instance-01", Contract.CapabilityProtocol.CurrentSchemaVersion,
            DateTime.UtcNow, 90, 2,
            [new Contract.AdvertisedCapabilityDto("cli-execution:codex", "cli-execution", "ready")]));
        await supervisor.TickAsync("agent-runner-01");
        var recovered = Assert.Single(supervisor.Snapshot());
        Assert.Equal(RunnerLinkStates.Up, recovered.State);
        Assert.Equal(0, recovered.Attempt);
        Assert.Null(recovered.NextRetryAt);

        var killedForward = launcher.Forward!;
        killedForward.StandardError = "ssh: connect to host runner port 22: No route to host";
        killedForward.Exit(255);
        await supervisor.TickAsync("agent-runner-01");
        var noRoute = Assert.Single(supervisor.Snapshot());
        Assert.Equal(RunnerLinkStates.Reconnecting, noRoute.State);
        Assert.Equal("no-route", noRoute.Transport);
        Assert.Contains("transport: no-route", noRoute.LastError);
        await supervisor.TickAsync("agent-runner-01");
        Assert.Equal(RunnerLinkStates.Connecting, Assert.Single(supervisor.Snapshot()).State);
        Assert.NotSame(killedForward, launcher.Forward);
        registry.AdvertiseCapabilities("agent-runner-01", new Contract.CapabilityAdvertisementRequest(
            "agent-runner-01", "instance-01", Contract.CapabilityProtocol.CurrentSchemaVersion,
            DateTime.UtcNow, 90, 3,
            [new Contract.AdvertisedCapabilityDto("cli-execution:codex", "cli-execution", "ready")]));
        await supervisor.TickAsync("agent-runner-01");
        Assert.Equal(RunnerLinkStates.Up, Assert.Single(supervisor.Snapshot()).State);
        await supervisor.PauseAsync("agent-runner-01", CancellationToken.None);
        Assert.Equal(RunnerLinkStates.Paused, Assert.Single(supervisor.Snapshot()).State);
        Assert.True(launcher.Forward.Terminated);
        var feed = ReadWorkspaceBus();
        Assert.Contains("\"topic\":\"link_down\"", feed);
        Assert.Contains("\"topic\":\"link_up\"", feed);
        Assert.Contains("\"runnerId\":\"agent-runner-01\"", feed);
    }

    [Fact]
    public async Task LinkSupervisor_BackoffsWhenZombieCleanupOrForwardStartFails()
    {
        var launcher = new FakeLinkProcessLauncher();
        launcher.BoundedExitCodes.Enqueue(1);
        await using var factory = BuildFactory(runnerLinks: true, launcher: launcher);
        var supervisor = factory.Services.GetRequiredService<LinkSupervisor>();

        await supervisor.ReconnectAsync("agent-runner-01", "test", CancellationToken.None);
        await supervisor.TickAsync("agent-runner-01");
        var cleanupFailure = Assert.Single(supervisor.Snapshot());
        Assert.Equal(RunnerLinkStates.Reconnecting, cleanupFailure.State);
        Assert.Contains("listener cleanup failed", cleanupFailure.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(cleanupFailure.NextRetryAt);

        var forwardLauncher = new FakeLinkProcessLauncher { ForwardExitCodeOnStart = 1 };
        await using var forwardFactory = BuildFactory(runnerLinks: true, launcher: forwardLauncher);
        var forwardSupervisor = forwardFactory.Services.GetRequiredService<LinkSupervisor>();
        await forwardSupervisor.ReconnectAsync("agent-runner-01", "test", CancellationToken.None);
        await forwardSupervisor.TickAsync("agent-runner-01");
        await forwardSupervisor.TickAsync("agent-runner-01");
        var forwardFailure = Assert.Single(forwardSupervisor.Snapshot());
        Assert.Equal(RunnerLinkStates.Reconnecting, forwardFailure.State);
        Assert.Contains("before a heartbeat", forwardFailure.LastError);
        Assert.Equal(1, forwardFailure.Attempt);
        Assert.Contains("\"topic\":\"link_reconnect_failed\"", ReadWorkspaceBus());
    }

    [Fact]
    public async Task LinkSupervisor_ReportsHeldListenerOnceAndRecoversAfterRelease()
    {
        var launcher = new FakeLinkProcessLauncher();
        launcher.BoundedExitCodes.Enqueue(1);
        launcher.BoundedStdout.Enqueue("LISTENER pid=4321 ageSeconds=2643 owner=sshd uid=1000");
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var factory = BuildFactory(runnerLinks: true, launcher: launcher, timeProvider: time);
        var supervisor = factory.Services.GetRequiredService<LinkSupervisor>();

        await supervisor.ReconnectAsync("agent-runner-01", "test", CancellationToken.None);
        var blocked = Assert.Single(supervisor.Snapshot());
        Assert.Equal("remote-listener-held", blocked.BlockedBy);
        Assert.Equal(4321, blocked.RemoteListenerPid);
        Assert.Equal(2643, blocked.RemoteListenerAgeSeconds);
        Assert.Equal(120, (blocked.NextRetryAt!.Value - time.GetUtcNow().UtcDateTime).TotalSeconds);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(ReadWorkspaceBus(),
            "\\\"topic\\\":\\\"link_remote_listener_held\\\""));

        time.Advance(TimeSpan.FromSeconds(120));
        await supervisor.TickAsync("agent-runner-01");
        Assert.Null(Assert.Single(supervisor.Snapshot()).BlockedBy);
        await supervisor.TickAsync("agent-runner-01");
        var connecting = Assert.Single(supervisor.Snapshot());
        Assert.Equal(RunnerLinkStates.Connecting, connecting.State);
        Assert.Null(connecting.BlockedBy);
        Assert.Null(connecting.RemoteListenerPid);
    }

    [Fact]
    public async Task LinkSupervisor_AdoptsOneHealthyForwardAndReleasesItWhenPaused()
    {
        var launcher = new FakeLinkProcessLauncher();
        await using var factory = BuildFactory(runnerLinks: true, launcher: launcher);
        var supervisor = factory.Services.GetRequiredService<LinkSupervisor>();

        await supervisor.StartAsync(CancellationToken.None);
        var startup = Stopwatch.StartNew();
        while (startup.Elapsed < TimeSpan.FromMinutes(2)
               && supervisor.Snapshot().Single().State == RunnerLinkStates.Down)
            await Task.Delay(10);
        var adopted = Assert.Single(supervisor.Snapshot());
        Assert.Equal(RunnerLinkStates.Connecting, adopted.State);
        Assert.Null(adopted.ChildPid);
        Assert.Equal("adoption", adopted.LastProbe?.Kind);

        await supervisor.PauseAsync("agent-runner-01", CancellationToken.None);
        var paused = Assert.Single(supervisor.Snapshot());
        Assert.Equal(RunnerLinkStates.Paused, paused.State);
        Assert.Equal("adopted-listener-release", paused.LastProbe?.Kind);
        Assert.Equal(2, launcher.Commands.Count(command => !command.Arguments.Contains("-N")));
        await supervisor.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ConnectivityManifest_IsTheSingleRunnerLinkSourceAndPinsHostKeysAcrossRestart()
    {
        var knownHosts = Path.Combine(_root, "pinned_known_hosts");
        var manifest = Path.Combine(_root, "connectivity.json");
        await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, installationId = "inst-01", revision = 3,
            mode = "reverse-ssh-transition", package = "legacy-backend",
            serverOrigin = "http://127.0.0.1:5031", browserOrigin = "http://127.0.0.1:4011",
            linkOwner = "link-supervisor", enabledListeners = new[] { "legacy-api", "runner-tunnel", "browser" },
            runners = new[] { new { runnerId = "agent-runner-02", route = "reverse-ssh", sshTarget = "runner-02", knownHostsFile = knownHosts } },
        }));

        for (var boot = 0; boot < 2; boot++)
        {
            var launcher = new FakeLinkProcessLauncher();
            await using var factory = BuildFactory(launcher: launcher, connectivityManifest: manifest);
            var supervisor = factory.Services.GetRequiredService<LinkSupervisor>();
            Assert.Equal("agent-runner-02", Assert.Single(supervisor.Snapshot()).RunnerId);
            await supervisor.ReconnectAsync("agent-runner-02", "test", CancellationToken.None);
            await supervisor.TickAsync("agent-runner-02");
            var forward = Assert.Single(launcher.Commands, command => command.Arguments.Contains("-N"));
            Assert.Contains("127.0.0.1:15031:127.0.0.1:5031", forward.Arguments);
            Assert.Contains($"UserKnownHostsFile={knownHosts}", forward.Arguments);
            Assert.Equal("runner-02", forward.Arguments[^1]);
            Assert.All(launcher.Commands, command => Assert.Contains("StrictHostKeyChecking=yes", command.Arguments));
        }

        await using var both = BuildFactory(runnerLinks: true, connectivityManifest: manifest);
        var error = Assert.ThrowsAny<Exception>(() => both.Services.GetRequiredService<LinkSupervisor>());
        Assert.Contains("single owner", error.ToString());
    }

    [Fact]
    public async Task BackupCreate_VerifiesRealArchive_OutsideDataDirectory()
    {
        const string archiveEvidence = "backup fixture content\n";
        File.WriteAllText(Path.Combine(_root, "backup-fixture.txt"), archiveEvidence);
        await using var factory = BuildFactory(Environments.Production);
        using var client = factory.CreateClient();
        await WaitForStartupMigrationAsync(factory, client.Timeout);
        var environment = factory.Services.GetRequiredService<IWebHostEnvironment>();
        Assert.Equal(Environments.Production, environment.EnvironmentName);
        Assert.False(environment.IsDevelopment());
        var relativeToTemp = Path.GetRelativePath(Path.GetFullPath(Path.GetTempPath()), _root);
        Assert.False(
            Path.IsPathRooted(relativeToTemp)
            || relativeToTemp == ".."
            || relativeToTemp.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        // AGT-3729: the test host removes hosted services, so hold the kill switch lock as the running API does.
        using var hostLock = AgentStudio.Security.OperatorKillSwitchHostLock.TryAcquire(Path.Combine(_root, ".security"));
        Assert.NotNull(hostLock);
        // AGT-3574: backups no longer need maintenance; writes are held while the stores are read.
        var response = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "backup-create", dryRun = false, confirmation = "backup-create", idempotencyKey = "backup-test-key"
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, body.GetProperty("affected").GetInt32());
        Assert.Contains("No off-host target is configured", body.GetProperty("summary").GetString());
        var backups = Directory.GetFiles(_backups, "studio-backup-*" + BackupCatalog.ArchiveSuffix);
        Assert.Single(backups);
        Assert.True(File.Exists(backups[0] + ".sha256"));
        string? archived = null;
        using (var archive = File.OpenRead(backups[0]))
            BackupArchive.Read(archive, BackupKey.Load(_folders.BackupKey), null, (name, data, _) =>
            {
                if (name == "workspace/backup-fixture.txt") archived = new StreamReader(data).ReadToEnd();
            }, null);
        Assert.Equal(archiveEvidence, archived);
        Assert.DoesNotContain(archiveEvidence.Trim(), System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(backups[0])));
        Assert.DoesNotContain(Path.GetFullPath(_root) + Path.DirectorySeparatorChar, Path.GetFullPath(backups[0]));

        var verify = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "restore-verify", dryRun = false, confirmation = "restore-verify", idempotencyKey = "restore-test-key"
        });
        verify.EnsureSuccessStatusCode();
        var verifyBody = await verify.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, verifyBody.GetProperty("affected").GetInt32());
        var stagingRoot = Path.Combine(_backups, ".staging");
        Assert.False(Directory.Exists(stagingRoot) && Directory.EnumerateFileSystemEntries(stagingRoot).Any());

        var overview = await client.GetFromJsonAsync<JsonElement>("/api/v1/management/backups");
        Assert.True(overview.GetProperty("configured").GetBoolean());
        Assert.Equal("verified", overview.GetProperty("lastGood").GetProperty("verification").GetString());
        Assert.Equal("verified", overview.GetProperty("lastVerification").GetProperty("outcome").GetString());
        Assert.Equal("not-configured", overview.GetProperty("offHost").GetProperty("state").GetString());
        var archiveId = overview.GetProperty("lastGood").GetProperty("id").GetString()!;
        var contentPath = "/api/v1/management/backups/" + archiveId + "/contents";
        using (var anonymous = factory.CreateClient())
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(contentPath)).StatusCode);
        var contents = await client.GetFromJsonAsync<JsonElement>(contentPath);
        Assert.Equal(JsonValueKind.Object, contents.GetProperty("credentialFiles").ValueKind);
        Assert.Contains(contents.GetProperty("files").EnumerateArray(), file =>
            file.GetProperty("path").GetString() == "workspace/backup-fixture.txt");
        var operatorView = await client.GetFromJsonAsync<JsonElement>("/api/operator/backups");
        Assert.Equal(overview.GetProperty("lastGood").GetProperty("id").GetString(),
            operatorView.GetProperty("lastGood").GetProperty("id").GetString());
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/management/status");
        Assert.Equal(overview.GetProperty("lastGood").GetProperty("id").GetString(),
            status.GetProperty("backups").GetProperty("items")[0].GetProperty("id").GetString());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task DeliveryBounceRepair_DryRunThenRestoresIntegratedAndOverrideIncidentCards()
    {
        RunGit(_root, "init", "-q", "-b", "develop");
        RunGit(_root, "config", "user.email", "repair-test@example.invalid");
        RunGit(_root, "config", "user.name", "Delivery Repair Test");
        File.WriteAllText(Path.Combine(_root, "delivery.txt"), "accepted delivery\n");
        RunGit(_root, "add", "delivery.txt");
        RunGit(_root, "commit", "-q", "-m", "accepted delivery");
        var sha = RunGit(_root, "rev-parse", "HEAD");
        var folder = Path.Combine(_root, TaskStates.HumanReview, "incident-card");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "incident-card", key = "REP-1", title = "Incident card",
            state = TaskStates.HumanReview, projectName = "Management Test",
            mode = TaskModes.Coding, requiresIntegration = true,
            commits = new[] { new { sha, filesChanged = 1, at = RepairFixtureTime } },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(folder, "status.md"), "Result: accepted.\n");
        var overrideFolder = Path.Combine(_root, TaskStates.HumanReview, "override-card");
        Directory.CreateDirectory(overrideFolder);
        File.WriteAllText(Path.Combine(overrideFolder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "override-card", key = "REP-2", title = "Override card",
            state = TaskStates.HumanReview, projectName = "Management Test",
            mode = TaskModes.Coding, requiresIntegration = true,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(overrideFolder, "status.md"), "Result: accepted by operator.\n");

        await using var factory = BuildFactory();
        var timeline = factory.Services.GetRequiredService<TimelineLog>();
        void Append(string targetFolder, string from, string to, int minute) => timeline.Append(targetFolder, new TimelineEvent
        {
            Ts = new DateTime(2026, 10, 11, 7, minute, 0, DateTimeKind.Utc),
            Kind = TimelineEventKinds.LaneChanged,
            Details = new Dictionary<string, string>
            {
                ["from"] = from, ["to"] = to,
                [LaneChangeCauses.DetailKey] = LaneChangeCauses.AcceptanceIntegrationFailed,
                [LaneChangeCauses.DetailQualifierKey] = "delivery-verdict-stale",
            },
        });
        foreach (var targetFolder in new[] { folder, overrideFolder })
        {
            Append(targetFolder, TaskStates.Completed, TaskStates.AutoReview, 40);
            Append(targetFolder, TaskStates.AutoReview, TaskStates.HumanReview, 41);
        }
        var pipeline = factory.Services.GetRequiredService<PipelineExecutionLog>();
        pipeline.Begin(overrideFolder, PipelineCatalogue.Standard, "Management Test", "override-card");
        pipeline.RecordStep(overrideFolder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Skipped,
            StartedAt = RepairFixtureTime,
            CompletedAt = RepairFixtureTime,
            Verdict = "operator-override",
            Reason = "Operator accepted the delivery despite missing integration.",
        });
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var card = Assert.IsType<TaskInfo>(scanner.FindJob("incident-card", _root));
        var integration = factory.Services.GetRequiredService<TaskIntegrationStatusService>()
            .BuildLookup([card])[card.TaskKey];
        Assert.Equal(IntegrationStatuses.Integrated, integration.Status);
        var overrideBefore = Assert.IsType<TaskInfo>(scanner.FindJob("override-card", _root));
        var integrationService = factory.Services.GetRequiredService<TaskIntegrationStatusService>();
        var overrideStep = integrationService.ReadLatestMergeStep(overrideBefore);
        Assert.Equal("operator-override", overrideStep?.Verdict);
        Assert.True(DeliveryBounceRepairPolicy.IsEligible(overrideBefore,
            integrationService.BuildLookup([overrideBefore]).GetValueOrDefault(overrideBefore.TaskKey),
            timeline.ReadAll(overrideBefore.FolderPath), hasOperatorOverride: true));

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var preview = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "delivery-stale-repair-2026-10-11", dryRun = true,
            idempotencyKey = "incident-repair-preview",
        });
        preview.EnsureSuccessStatusCode();
        Assert.Equal(2, (await preview.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("matched").GetInt32());
        Assert.Equal(TaskStates.HumanReview,
            scanner.FindJob("incident-card", _root)?.State);

        var apply = await client.PostAsJsonAsync("/api/v1/management/commands", new
        {
            kind = "delivery-stale-repair-2026-10-11", dryRun = false,
            confirmation = "delivery-stale-repair-2026-10-11",
            idempotencyKey = "incident-repair-apply",
        });
        apply.EnsureSuccessStatusCode();
        Assert.Equal(2, (await apply.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("affected").GetInt32());
        scanner.InvalidateCache();
        var restored = Assert.IsType<TaskInfo>(scanner.FindJob("incident-card", _root));
        Assert.Equal(TaskStates.Completed, restored.State);
        Assert.Equal(CompletionClaimBases.IntegratedDelivery, restored.CompletionClaim?.Basis);
        Assert.False(DeliveryLanePolicy.IsAcceptedDeliveryStale(restored,
            factory.Services.GetRequiredService<TaskIntegrationStatusService>()
                .BuildLookup([restored])[restored.TaskKey]));
        var overrideCard = Assert.IsType<TaskInfo>(scanner.FindJob("override-card", _root));
        Assert.Equal(TaskStates.Completed, overrideCard.State);
        Assert.Equal(CompletionClaimBases.OperatorOverride, overrideCard.CompletionClaim?.Basis);
        Assert.False(DeliveryLanePolicy.IsAcceptedDeliveryStale(overrideCard,
            factory.Services.GetRequiredService<TaskIntegrationStatusService>()
                .BuildLookup([overrideCard])[overrideCard.TaskKey]));
    }

    [Fact]
    public async Task RunnerRegistration_ProjectsItsHeartbeatIntoClients()
    {
        var identities = Path.Combine(_root, "identities");
        Directory.CreateDirectory(identities);
        await File.WriteAllTextAsync(Path.Combine(identities, "agent-runner-heartbeat.json"), """
            {
              "id": "agent-runner-heartbeat",
              "displayName": "agent-runner-heartbeat",
              "kind": "service",
              "registeredAt": "2026-09-06T08:00:00Z"
            }
            """);
        await using var factory = BuildFactory();
        using var runner = factory.CreateClient();

        var registration = await runner.PutAsJsonAsync(
            "/api/v1/runners/agent-runner-heartbeat",
            new Contract.RegisterRunnerRequest(
                "agent-runner-heartbeat", "host-heartbeat", "coding-1", "1.2.3",
                Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor]));
        registration.EnsureSuccessStatusCode();

        var clients = await runner.GetFromJsonAsync<JsonElement[]>("/api/clients");
        var projected = Assert.Single(clients!, item =>
            item.GetProperty("id").GetString() == "agent-runner-heartbeat");
        Assert.Equal(JsonValueKind.String, projected.GetProperty("lastSeenAt").ValueKind);
        Assert.True(projected.GetProperty("lastSeenAt").GetDateTime() > new DateTime(2026, 9, 6, 8, 0, 0, DateTimeKind.Utc));
    }

    private static string RunGit(string path, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output.Trim();
    }

    private WebApplicationFactory<Program> BuildFactory(
        string environment = "Test",
        IProviderAuthProvisioner? provisioner = null,
        bool runnerLinks = false,
        IRunnerLinkProcessLauncher? launcher = null,
        StableReleaseIdentity? stableRelease = null,
        TimeProvider? timeProvider = null,
        string? connectivityManifest = null,
        ManagementStatisticsCache? statisticsCache = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => ManagementApiTests.Configure(
            builder, _folders, environment, provisioner, runnerLinks, launcher, stableRelease, timeProvider,
            connectivityManifest, statisticsCache));

    private async Task WaitForStartupMigrationAsync(WebApplicationFactory<Program> factory, TimeSpan timeout)
    {
        // The hosted service starts project chat migration during host startup.
        // Its state file is created by Begin and cleared
        // by Complete, so an absent file is not evidence that boot settled.
        var stateFile = Path.Combine(_root, ".metadata", "migrations.json");
        var migrations = factory.Services.GetRequiredService<MigrationStateStore>();
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            while (true)
            {
                if (File.Exists(stateFile))
                {
                    var active = migrations.List().FirstOrDefault(item => item.Id == "project-chat-v1");
                    if (active is null) return;
                    if (active.State == "failed")
                        throw new Xunit.Sdk.XunitException($"Project chat startup migration failed: {active.Detail}");
                }
                await Task.Delay(25, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new Xunit.Sdk.XunitException("Project chat startup migration did not settle before the client deadline.");
        }
    }

    private string ReadWorkspaceBus()
    {
        var root = Path.Combine(_root, "logs", "bus");
        return Directory.Exists(root)
            ? string.Concat(Directory.GetFiles(root, "*.jsonl", SearchOption.AllDirectories).Select(File.ReadAllText))
            : string.Empty;
    }

    private static string CreateServerDataDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "agent-studio-server-data", "AGT-2194",
            "server-" + Guid.NewGuid().ToString("N"));
        return Path.GetFullPath(root);
    }

    public void Dispose() => _folders.Delete();
}

internal sealed class FakeLinkProcessLauncher : IRunnerLinkProcessLauncher
{
    private int _pid = 1000;
    public List<SshCommand> Commands { get; } = [];
    public FakeLinkProcess? Forward { get; private set; }
    public Queue<int> BoundedExitCodes { get; } = [];
    public Queue<string> BoundedStdout { get; } = [];
    public int? ForwardExitCodeOnStart { get; init; }

    public IRunnerLinkProcess Start(SshCommand command)
    {
        Commands.Add(command);
        var process = new FakeLinkProcess(++_pid, command.Arguments.Contains("-N"));
        if (command.Arguments.Contains("-N"))
        {
            Forward = process;
            if (ForwardExitCodeOnStart is { } code) process.Exit(code);
        }
        else
        {
            process.StandardOutput = BoundedStdout.TryDequeue(out var stdout) ? stdout : "";
            process.Exit(BoundedExitCodes.TryDequeue(out var code) ? code : 0);
        }
        return process;
    }

    public void Dispose() { }
}

internal sealed class FakeLinkProcess(int pid, bool longRunning) : IRunnerLinkProcess
{
    private readonly TaskCompletionSource<int> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Pid { get; } = pid;
    public bool HasExited { get; private set; } = !longRunning;
    public int? ExitCode { get; private set; } = longRunning ? null : 0;
    public string StandardOutput { get; set; } = "";
    public string StandardError { get; set; } = "";
    public bool Terminated { get; private set; }

    public void Exit(int code)
    {
        HasExited = true;
        ExitCode = code;
        _completion.TrySetResult(code);
    }

    public Task<int> WaitAsync(CancellationToken cancellationToken)
        => HasExited ? Task.FromResult(ExitCode ?? 0) : _completion.Task.WaitAsync(cancellationToken);

    public Task TerminateAsync(CancellationToken cancellationToken)
    {
        Terminated = true;
        Exit(137);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
