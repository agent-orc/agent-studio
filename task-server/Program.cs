using AgentStudio.TaskServer.Contracts.GitHubApp;
using AgentStudio.CliHosting.RuntimeAssets;
using AgentStudio.TaskServer.Diagnostics;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Recovery;
using AgentStudio.TaskServer.AttemptCredentials;
using AgentStudio.TaskServer.RootKeys;
using AgentStudio.Tokens;
using Microsoft.Extensions.Options;
using System.Text.Json;

if (RuntimeAssetProbe.TryRun(args, typeof(Program).Assembly, out var runtimeAssetProbeExit))
    return runtimeAssetProbeExit;

if (args.Length > 0 && args[0] == "attempt-credentials")
    return await AgentStudio.TaskServer.AttemptCredentials.AttemptCredentialImportCommand.RunAsync(args[1..], default);

if (args is ["kubernetes-fixture", .. var fixtureArgs])
    return await AgentStudio.TaskServer.Execution.KubernetesFixtureCommand.RunAsync(fixtureArgs);

if (args is ["root-key", .. var rootKeyArgs])
    return AttemptRootKeyCommand.Run(rootKeyArgs, Console.Out, Console.Error);

TaskServerCommandLine command;
try
{
    command = TaskServerCommandLine.Parse(args);
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

if (command.Kind == TaskServerCommandKind.Version)
{
    Console.WriteLine($"task-server {TaskServerBuildIdentity.Current.DisplayVersion}");
    return 0;
}

if (command.Kind == TaskServerCommandKind.Retention)
    return await RetentionCommand.RunAsync(command.Retention!, default);

var builder = WebApplication.CreateBuilder(command.HostArguments);
if (string.Equals(Environment.GetEnvironmentVariable("TASK_SERVER_PROFILE"), "local-compatibility", StringComparison.OrdinalIgnoreCase))
    builder.Configuration.AddJsonFile("appsettings.LocalCompatibility.json", optional: false, reloadOnChange: false);
var taskServerSection = builder.Configuration.GetSection(TaskServerOptions.SectionName);
var taskServerRequestBodyLimit = taskServerSection.GetValue<long?>(nameof(TaskServerOptions.MaxRequestBodyBytes))
    ?? ReviewReportLimits.MaxRequestBodyBytes;
var modelRouteAdmissionEnabled = taskServerSection.GetValue<bool>(nameof(TaskServerOptions.ModelRouteAdmissionEnabled));
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize = taskServerRequestBodyLimit);
builder.Services.AddSingleton(serviceProvider =>
    TaskServerBootstrapOptions.Load(
        serviceProvider.GetRequiredService<IConfiguration>()));
builder.Services.AddTaskServerHostIdentity();
builder.Services.AddSingleton<TaskServerStartupExecutionAdmission>();
builder.Services
    .AddOptions<TaskServerOptions>()
    .Bind(taskServerSection)
    .Configure<TaskServerBootstrapOptions>((options, bootstrap) =>
    {
        options.DataDirectory = bootstrap.StorePath;
        options.BackupDirectory = bootstrap.BackupPath;
        options.ListenUrl = bootstrap.ListenUrl;
        options.RequireHostProjectPolicy ??= bootstrap.RequiresAuthentication;
    })
    .Configure<IConfiguration>((options, configuration) =>
    {
        if (!string.IsNullOrWhiteSpace(configuration["ARCHIVE_PATH"]))
            options.RetentionArchivePath = configuration["ARCHIVE_PATH"];
    })
    .Validate(options => options.ModelCallDetailRetentionDays is >= 30 and <= 365,
        "TaskServer model call detail retention must be between 30 and 365 days.");
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton(new HostQuotaCoordinator(
    builder.Configuration.GetValue<int?>("Quota:TtlSeconds") ?? HostQuotaCoordinator.DefaultTtlSeconds));
builder.Services.AddHttpClient(nameof(HttpWorkspaceQuotaAdmission), client =>
    client.Timeout = TimeSpan.FromSeconds(3));
builder.Services.AddHttpClient(nameof(TaskServerModelSelectionPoster), client =>
    client.Timeout = TimeSpan.FromSeconds(3))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<TaskServerModelRoutingClient>();
builder.Services.AddSingleton<TaskServerModelSelectionPoster>();
if (modelRouteAdmissionEnabled)
{
    builder.Services.AddHttpClient(nameof(HttpModelRouteAdmission), client => client.Timeout = TimeSpan.FromSeconds(3))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddSingleton<HttpModelRouteAdmission>();
    builder.Services.AddSingleton<IModelRouteAdmission>(services => services.GetRequiredService<HttpModelRouteAdmission>());
}
// Without a meter URL quota admission is off: no admission object, no per-claim event, one startup log line.
if (!string.IsNullOrWhiteSpace(taskServerSection[nameof(TaskServerOptions.QuotaAdmissionBaseUrl)]))
{
    builder.Services.AddSingleton<IWorkspaceQuotaAdmission, HttpWorkspaceQuotaAdmission>();
    builder.Services.AddHostedService<ModelRouteExecutionPublisher>();
}
builder.Services.AddSignalR();
// The contributor lane check reads the same single property the binder binds.
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.AllowDuplicateProperties = false;
    options.SerializerOptions.TypeInfoResolver = TeamMemberDataNames.ApiResolver;
});
builder.Services.AddSingleton<IResultFinalizationSummaryGenerator, ApplicationResultFinalizationSummaryGenerator>();
builder.Services.AddSingleton<CodexRunsPerSignInCache>();
builder.Services.AddSingleton<TaskServerStore>();
builder.Services.AddSingleton<ITokenPricing, TokenEconomyPriceProvider>();
builder.Services.AddSingleton<ModelCallStore>();
builder.Services.AddHostedService<ModelCallRetentionService>();
builder.Services.AddSingleton<ArtifactChunkStore>();
builder.Services.AddSingleton<IAttemptRootSecretStore>(services =>
    services.GetRequiredService<TaskServerStore>().AttemptRoots);
builder.Services.AddHttpClient<AgentStudio.TaskServer.AttemptCredentials.IRepositoryTokenIssuer,
    AgentStudio.TaskServer.AttemptCredentials.GitHubAppTokenIssuer>(client => client.Timeout = TimeSpan.FromSeconds(20));
// SM-11: tokens of finished attempts are revoked even when their host never tears down.
builder.Services.AddHostedService<AgentStudio.TaskServer.AttemptCredentials.AttemptCredentialCompletionSweep>();
builder.Services.AddSingleton(services =>
{
    var store = services.GetRequiredService<TaskServerStore>();
    return new DeviceLoginSessions(services.GetRequiredService<TimeProvider>(), async (request, actor, ct) =>
        _ = await store.RecordStudioProviderAuthEventAsync(request, actor, ct));
});
builder.Services.AddHostedService<DeviceLoginAuditSweep>();
builder.Services.AddSingleton<AgentStudio.TaskServer.Diagnostics.ManagedCpuSampler>();
builder.Services.AddHostedService<AuthorCheckSweep>();
builder.Services.AddSingleton<RunnerGitSetupStore>();
builder.Services.AddHttpClient("github-app", client => client.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<AgentStudio.TaskServer.Contracts.GitHubApp.IGitHubAppVault, AttemptRootGitHubAppVault>();
builder.Services.AddSingleton<AgentStudio.TaskServer.Contracts.GitHubApp.IRegisteredRepositoryCatalog, TaskServerRepositoryCatalog>();
builder.Services.AddSingleton(new HostedRepositoryCredentials(
    builder.Configuration["HostedGit:BaseUrl"], builder.Configuration["HostedGit:KeyFile"], TimeProvider.System));
builder.Services.AddSingleton(services => new AgentStudio.TaskServer.Contracts.GitHubApp.GitHubAppBroker(
    new AgentStudio.TaskServer.Contracts.GitHubApp.GitHubAppClient(
        services.GetRequiredService<IHttpClientFactory>().CreateClient("github-app"), TimeProvider.System),
    services.GetRequiredService<AgentStudio.TaskServer.Contracts.GitHubApp.IGitHubAppVault>(),
    services.GetRequiredService<AgentStudio.TaskServer.Contracts.GitHubApp.IRegisteredRepositoryCatalog>(),
    TimeProvider.System, services.GetRequiredService<HostedRepositoryCredentials>()));
builder.Services.AddHostedService<GitHubAppVisibilityRefreshService>();
builder.Services.AddSingleton<RuntimeCapacitySettingsService>();
builder.Services.AddSingleton<HostProjectPolicyService>();
builder.Services.AddSingleton<LegacyMigrationService>();
builder.Services.AddSingleton<RetentionManagementService>();
builder.Services.AddSingleton<FullBackupManagementService>();
builder.Services.AddSingleton<IRetentionRuntimeLoadGate, SystemRetentionRuntimeLoadGate>();
builder.Services.AddSingleton<ITaskServerEventPublisher, SignalRTaskServerEventPublisher>();
builder.Services.AddSingleton<IResultRefDeleter, GitResultRefDeleter>();
builder.Services.AddSingleton<IStudioEventPublisher, SignalRStudioEventPublisher>();
builder.Services.AddSingleton<StudioChatAttachmentStore>();
builder.Services.AddSingleton<StudioLifecycleCoordinator>();
builder.Services.AddStudioP2Services();
builder.Services.AddHostedService<TaskServerInvariantReconciliationService>();
builder.Services.AddHostedService<ResultRefGcHostedService>();
builder.Services.AddHostedService<RetentionSchedulerHostedService>();
builder.Services.AddHostedService(sp => new OperatorCaseRetentionService(
    () => sp.GetRequiredService<TaskServerStore>().WritableOperatorCases,
    sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<OperatorCaseRetentionService>>()));
builder.Services.AddHostedService<CredentialReminderHostedService>();
builder.Services.AddHostedService<ReviewCapabilityBlockerMonitor>();
builder.Services.AddSingleton(services =>
{
    var options = services.GetRequiredService<IOptions<TaskServerOptions>>().Value;
    var broker = services.GetRequiredService<GitHubAppBroker>();
    return new GitHubRepositoryGit(options.GitCommand,
        (repository, access, ct) => broker.IssueDedicatedAsync(repository.CloneUrl, access, ct));
});
builder.Services.AddSingleton(services =>
{
    var options = services.GetRequiredService<IOptions<TaskServerOptions>>().Value;
    return new WorkspaceExportGit(options.GitCommand, remoteGit: services.GetRequiredService<GitHubRepositoryGit>(),
        repositoryUrl: options.WorkspaceRepositoryUrl);
});
builder.Services.AddSingleton<WorkspaceExportService>();
builder.Services.AddSingleton<WorkspaceExportStatus>();
builder.Services.AddHostedService<WorkspaceExportHostedService>();

var configuredUrl = builder.Configuration["LISTEN_URL"]
                    ?? builder.Configuration[$"{TaskServerOptions.SectionName}:ListenUrl"];
if (!string.IsNullOrWhiteSpace(configuredUrl)
    && !builder.Environment.IsEnvironment("Testing")
    && string.IsNullOrWhiteSpace(builder.WebHost.GetSetting(WebHostDefaults.ServerUrlsKey)))
    builder.WebHost.UseUrls(configuredUrl);

builder.Services.AddSingleton<ICodingRoleHandoff, SshCodingRoleHandoff>();

await using var app = builder.Build();
var attemptKeyDataDirectory = app.Services.GetRequiredService<IOptions<TaskServerOptions>>().Value.ResolveDataDirectory();
using var attemptKeyLease = RootKeyRotation.Lock(attemptKeyDataDirectory, exclusive: false);
new RootKeyRotation(EncryptedAttemptRootSecretStore.DirectoryFor(attemptKeyDataDirectory)).RequireIdle();
if (command.Kind == TaskServerCommandKind.Serve)
    app.Services.GetRequiredService<IOptions<TaskServerOptions>>().Value.ValidateInstallationEnvironment();
if (command.Kind == TaskServerCommandKind.Serve && modelRouteAdmissionEnabled)
    app.Services.GetRequiredService<IOptions<TaskServerOptions>>().Value.ValidateModelRouteAdmission();
if (command.Kind == TaskServerCommandKind.WorkspaceGit)
{
    var options = app.Services.GetRequiredService<IOptions<TaskServerOptions>>().Value;
    var target = Path.GetFullPath(command.ExportTarget!);
    var git = app.Services.GetRequiredService<WorkspaceExportGit>();
    var timeout = TimeSpan.FromSeconds(Math.Clamp(options.WorkspaceExportPushTimeoutSeconds, 10, 3600));
    var result = await git.SynchronizeAsync(command.WorkspaceGitOperation!, target, WorkspaceExportGit.Branch(options), timeout, default);
    if (result.Code == 0) return 0;
    Console.Error.WriteLine($"Task Server workspace {command.WorkspaceGitOperation} failed: {result.Error}");
    return 1;
}
var store = app.Services.GetRequiredService<TaskServerStore>();
// The broker lists the store's repositories, so the store reads GitHub's visibility through this hook.
store.ReportedRepositoryPrivate = app.Services
    .GetRequiredService<AgentStudio.TaskServer.Contracts.GitHubApp.GitHubAppBroker>().ReportedPrivate;
var migration = app.Services.GetRequiredService<LegacyMigrationService>();
var commandJson = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
if (command.Kind == TaskServerCommandKind.Inventory)
{
    try
    {
        var source = Path.GetFullPath(command.Source!);
        var inventory = await migration.InventoryAsync(
            new LegacyMigrationRequest(
                source,
                command.WorkspaceName ?? Path.GetFileName(source),
                FreezeConfirmed: false),
            default);
        PrintInventoryTable(inventory, Console.Error);
        Console.WriteLine(JsonSerializer.Serialize(inventory, commandJson));
        return 0;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Task Server inventory failed: {exception.Message}");
        return 1;
    }
}

if (command.Kind == TaskServerCommandKind.Import)
{
    try
    {
        var inventoryJson = await File.ReadAllTextAsync(Path.GetFullPath(command.InventoryPath!));
        var inventory = JsonSerializer.Deserialize<LegacyMigrationInventory>(inventoryJson, commandJson)
                        ?? throw new InvalidDataException("The inventory JSON root is null.");
        LegacyMigrationService.ValidateInventoryHash(inventory);
        await store.InitializeAsync();
        if (command.Mode == TaskServerMode.Maintenance && store.Mode != TaskServerMode.Maintenance)
            await store.ChangeModeAsync(
                new ChangeModeRequest(TaskServerMode.Maintenance, "offline legacy import command"),
                "task-server-import-command",
                default);
        var source = Path.GetFullPath(command.Source!);
        var result = await migration.ImportAsync(
            new LegacyMigrationRequest(
                source,
                command.WorkspaceName ?? Path.GetFileName(inventory.LegacyRoot),
                FreezeConfirmed: true,
                ExpectedMigrationId: inventory.MigrationId,
                RequireAttemptAuthority: inventory.AuthorityEpoch > 0),
            inventory,
            "task-server-import-command",
            default);
        Console.WriteLine(JsonSerializer.Serialize(result, commandJson));
        return 0;
    }
    catch (Exception exception)
    {
        var code = exception is TaskServerConflictException conflict ? $" [{conflict.Code}]" : string.Empty;
        Console.Error.WriteLine($"Task Server import failed{code}: {exception.Message}");
        return 1;
    }
}

if (command.Kind == TaskServerCommandKind.Export)
{
    try
    {
        // Read-only on the store: no lease quarantine, so it may run beside a live server.
        await store.InitializeForBackupAsync();
        var target = Path.GetFullPath(command.ExportTarget!);
        var exported = await app.Services.GetRequiredService<WorkspaceExportService>().ExportAsync(target, default);
        WorkspaceExportCommit? committed = null;
        if (command.ExportCommit && WorkspaceExportGit.IsRepository(target))
            committed = await app.Services.GetRequiredService<WorkspaceExportGit>().CommitAsync(target, exported, default);
        Console.WriteLine(JsonSerializer.Serialize(new { export = exported, commit = committed }, commandJson));
        return committed?.Error is null ? 0 : 1;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Task Server export failed: {exception.Message}");
        return 1;
    }
}

if (command.Kind == TaskServerCommandKind.Backup)
{
    try
    {
        await store.InitializeForBackupAsync();
        var backup = await store.CreateBackupAsync(
            new BackupRequest(command.BackupName ?? "timer"),
            "task-server-backup-command",
            default);
        Console.WriteLine(JsonSerializer.Serialize(
            backup,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return 0;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Task Server backup failed: {exception.Message}");
        return 1;
    }
}

if (command.Kind == TaskServerCommandKind.FullBackup)
{
    try
    {
        await store.InitializeForBackupAsync();
        var fullBackupCommand = command.FullBackup!;
        object result = fullBackupCommand.Operation switch
        {
            "full" => await store.CreateFullBackupAsync("task-server-backup-command", default),
            "verify-full" => await store.VerifyFullBackupAsync(fullBackupCommand.BackupId!, default),
            "restore-full" => await store.RestoreFullBackupAsync(fullBackupCommand.BackupId!, "task-server-backup-command", default),
            _ => throw new InvalidOperationException($"Unknown full backup operation '{fullBackupCommand.Operation}'."),
        };
        Console.WriteLine(JsonSerializer.Serialize(
            result, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = fullBackupCommand.Json }));
        return 0;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Task Server full backup failed: {exception.Message}");
        return 1;
    }
}

if (command.Kind == TaskServerCommandKind.Recovery)
    return await RecoveryCommand.RunAsync(
        command.Recovery!, store, app.Services.GetRequiredService<IOptions<TaskServerOptions>>().Value, default);

await store.InitializeAsync(app.Lifetime.ApplicationStopping);
if (store.QuotaAdmissionState == WorkspaceQuotaAdmissionStates.Off)
    app.Logger.LogWarning(
        "quota-admission off: TaskServer:QuotaAdmissionBaseUrl is not configured; coding, review and gate claims are not metered.");
else
    // Warm the verdict cache in the background so the first claims after a start find verdicts.
    await store.StartWorkspaceQuotaRefreshesAsync("task-server", app.Lifetime.ApplicationStopping);
var bootstrap = app.Services.GetRequiredService<TaskServerBootstrapOptions>();
if (bootstrap.RequiresAuthentication)
{
    await BootstrapPrincipalAsync(
        store,
        "bootstrap-studio",
        TaskServerPrincipalKinds.Studio,
        bootstrap.StudioAuthenticationToken,
        runnerId: null,
        app.Lifetime.ApplicationStopping);
    await BootstrapPrincipalAsync(
        store,
        "bootstrap-engine",
        TaskServerPrincipalKinds.Engine,
        bootstrap.EngineAuthenticationToken,
        runnerId: null,
        app.Lifetime.ApplicationStopping);
    if (bootstrap.BootstrapRunnerAuthenticationToken is not null)
        await BootstrapPrincipalAsync(
            store,
            $"runner:{bootstrap.BootstrapRunnerId}",
            TaskServerPrincipalKinds.Runner,
            bootstrap.BootstrapRunnerAuthenticationToken,
            bootstrap.BootstrapRunnerId,
            app.Lifetime.ApplicationStopping,
            repositoryWrite: true,
            role: RunnerCredentialRoles.Coding);
    if (bootstrap.BootstrapReviewRunnerAuthenticationToken is not null)
        await BootstrapPrincipalAsync(
            store,
            $"runner:{bootstrap.BootstrapReviewRunnerId}",
            TaskServerPrincipalKinds.Runner,
            bootstrap.BootstrapReviewRunnerAuthenticationToken,
            bootstrap.BootstrapReviewRunnerId,
            app.Lifetime.ApplicationStopping,
            role: RunnerCredentialRoles.Review);
    if (bootstrap.BootstrapIntegrationRunnerAuthenticationToken is not null)
        await BootstrapPrincipalAsync(
            store,
            $"runner:{bootstrap.BootstrapIntegrationRunnerId}",
            TaskServerPrincipalKinds.Runner,
            bootstrap.BootstrapIntegrationRunnerAuthenticationToken,
            bootstrap.BootstrapIntegrationRunnerId,
            app.Lifetime.ApplicationStopping,
            repositoryWrite: true,
            role: RunnerCredentialRoles.Integration);
    if (bootstrap.LegacyRunnerAuthenticationToken is not null)
        await BootstrapPrincipalAsync(
            store,
            "deprecated-shared-runner",
            TaskServerPrincipalKinds.Runner,
            bootstrap.LegacyRunnerAuthenticationToken,
            runnerId: null,
            app.Lifetime.ApplicationStopping);
}
var armDecision = await store.ArmOwnerBootstrapCodeAsync(
    bootstrap.OwnerBootstrapCode, app.Lifetime.ApplicationStopping);
if (armDecision == OwnerBootstrapPolicy.ArmDecision.KeepArmedIgnoreDifferentFile)
    Console.Error.WriteLine(
        "owner-bootstrap: the configured code file differs from the armed code; the armed code is kept. Rotate only by restoring the original file.");
else if (armDecision != OwnerBootstrapPolicy.ArmDecision.NoCode)
    Console.WriteLine($"owner-bootstrap: {armDecision}");
app.UseRouting();
app.UsePublicDemoExecutionLock();
app.UseMiddleware<TaskServerAuthenticationMiddleware>();
app.UseMiddleware<StudioContributorMiddleware>();
app.UseMiddleware<TaskServerProtocolMiddleware>();
app.UseMiddleware<ArtifactRequestLimitMiddleware>();
app.MapTaskServerEndpoints();
app.MapTaskServerHostIdentity();
app.MapCpuSampleEndpoints();
TaskServerModelRoutingClient.MapServiceVerification(app);
app.MapSourceFactsEndpoints();
app.MapReleaseSuiteVerdictEndpoints();
app.MapBoardReadModelEndpoints();
app.MapTaskArtifactsEndpoints();
app.MapOperationPermitEndpoints();
app.MapCredentialRunbookEndpoints();
app.MapStudioEndpoints();
// Studio route-ownership P1 "task detail and hosts" bundle
// (docs/studio-route-ownership/index.html).
app.MapStudioHostsEndpoints();
app.MapDeviceLoginEndpoints();
app.MapStudioProjectMetaEndpoints();
app.MapStudioRunnerOrchestratorEndpoints();
app.MapStudioTaskMetadataEndpoints();
app.MapStudioTaskLifecycleExtrasEndpoints();
app.MapStudioTaskArtifactsEndpoints();
app.MapStudioTaskHistoryEndpoints();
app.MapStudioTaskReviewEndpoints();
app.MapReviewCapabilityBlockerEndpoints();
app.MapStudioWorkspaceEndpoints();
// Studio route-ownership P2 "operations and insight" bundle
// (docs/studio-route-ownership/index.html).
app.MapStudioOperationsEndpoints();
app.MapStudioP2Endpoints();
app.MapModelCallEndpoints();
// Studio route-ownership P3 "administration and long tail" bundle
// (docs/studio-route-ownership/index.html). No new migration - every route
// reads a table a P0-P2 bundle already owns.
app.MapStudioP3AdministrationEndpoints();
app.MapIdentityBootstrapEndpoints();
app.MapRunnerGitSetupEndpoints();
app.MapGitHubAppEndpoints();
app.MapHostJoinTokenEndpoints();
app.MapHub<TaskServerEventsHub>("/hubs/events")
    .RequireTaskServerScope(TaskServerScopes.EventsSubscribe);
app.MapHub<TaskServerStudioHub>(TaskServerHubProtocol.StudioHubPath)
    .RequireTaskServerScope(TaskServerScopes.EventsSubscribe);
TaskServerPublicDemoExecutionRouteInventory.ValidateStartup(
    app,
    app.Services.GetRequiredService<TaskServerStartupExecutionAdmission>());
static async Task BootstrapPrincipalAsync(
    TaskServerStore store,
    string principalId,
    string kind,
    string? configuredCredential,
    string? runnerId,
    CancellationToken cancellationToken,
    bool repositoryWrite = false,
    string? role = null)
{
    var issued = await store.EnsureBootstrapPrincipalAsync(
        principalId,
        kind,
        configuredCredential,
        runnerId,
        cancellationToken,
        repositoryWrite,
        role);
    if (issued is not null && configuredCredential is null)
        Console.WriteLine(
            $"INITIAL {kind.ToUpperInvariant()} CREDENTIAL (shown once): {issued.Credential}");
    else if (issued is not null)
        Console.WriteLine($"Initial {kind} principal created with the configured credential file.");
}

await app.StartAsync();
if (modelRouteAdmissionEnabled)
{
    var routing = app.Services.GetRequiredService<HttpModelRouteAdmission>();
    if (!await routing.VerifyCredentialAsync(app.Lifetime.ApplicationStopping)
        && !app.Lifetime.ApplicationStopping.IsCancellationRequested)
        app.Logger.LogWarning(
            "Studio has not verified the Task Server model routing identity. Claims still require a routing decision.");
}
await app.WaitForShutdownAsync();
return 0;

static void PrintInventoryTable(LegacyMigrationInventory inventory, TextWriter writer)
{
    writer.WriteLine("Project | State | Tasks");
    writer.WriteLine("--------|-------|------");
    foreach (var project in inventory.ProjectCounts ?? [])
    foreach (var state in project.States.OrderBy(item => item.Key, StringComparer.Ordinal))
        writer.WriteLine($"{project.Project} | {state.Key} | {state.Value}");
    writer.WriteLine($"TOTAL | all | {inventory.Tasks}");
    writer.WriteLine(
        $"Dossiers {inventory.Dossiers}; events {inventory.Events}; artifacts {inventory.Artifacts}; " +
        $"sessions {inventory.OrchestratorSessions}; chats {inventory.ContextChats}/{inventory.ContextChatTurns} turns");
    writer.WriteLine(
        $"Authority {inventory.AttemptAuthorityRecords} attempts/{inventory.Leases} leases; " +
        $"integration {inventory.PendingIntegrationRecords} pending/{inventory.IntegrationRecords} history; " +
        $"Git {inventory.GitCommits} commits/{inventory.DeliveryRefs} delivery refs/{inventory.ResultRefs} result refs");
    var orphans = inventory.OrphanedReferences ?? new LegacyMigrationOrphanCounts();
    writer.WriteLine(
        $"Orphan warnings {orphans.CodingAttempts} coding/{orphans.ReviewAttempts} review/" +
        $"{orphans.Leases} leases/{orphans.FenceCounters} fences/{orphans.IntegrationRecords} integration");
    writer.WriteLine($"Bus references {inventory.BusLogFiles} files/{inventory.BusLogBytes} bytes");
    writer.WriteLine($"Inventory SHA-256: {inventory.InventorySha256}");
}

public partial class Program;
