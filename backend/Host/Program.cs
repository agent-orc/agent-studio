using AgentStudio.TaskServer.Contracts;
using AgentStudio.CliHosting.RuntimeAssets;
using AgentStudio.Dispatch;


using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using AgentStudio.Telemetry;
using AgentStudio.Host;
using AgentStudio.Operator;
using AgentStudio.Registry;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog;
using Serilog.Events;

if (RuntimeAssetProbe.TryRun(args, typeof(Program).Assembly, out var runtimeAssetProbeExit))
{
    Environment.ExitCode = runtimeAssetProbeExit;
    return;
}

if (args is [ServingGeneration.ProbeCommand, var workspace, var stateRoot])
{
    try
    {
        Environment.ExitCode = ServingGeneration.Probe(workspace, stateRoot, Console.Out);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
        or InvalidDataException or NotSupportedException or System.Text.Json.JsonException or OverflowException)
    {
        Console.Error.WriteLine($"Serving candidate verification failed. {exception.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--downgrade-attempt-authority-schema6", var taskRepository])
{
    if (ServingGeneration.IsManaged(taskRepository))
        throw new InvalidOperationException("Managed serving generations require rollback by verified transfer.");
    AgentStudio.Runner.AttemptAuthorityService.DowngradeToSchema6(taskRepository);
    return;
}

if (args is ["--remote-build-test-gate-worker", var remoteGateRequest])
{
    Environment.ExitCode = await AgentStudio.Pipeline.RemoteGateWorker.RunAsync(remoteGateRequest);
    return;
}

if (args is ["--pull-build-test-gate-worker", var serverUrl])
{
    Environment.ExitCode = await AgentStudio.Pipeline.PullGateDaemon.RunAsync(serverUrl);
    return;
}

// Security model SM-2: the out-of-band kill switch on the control plane host.
if (args is [AgentStudio.Security.OperatorKillSwitchCommand.Flag, .. var killSwitchArgs])
{
    Environment.ExitCode = await AgentStudio.Security.OperatorKillSwitchCommand.RunAsync(killSwitchArgs, Console.Out);
    return;
}

if (args is [AgentStudio.Security.BreakGlassWindowCommand.Flag, .. var breakGlassArgs])
{
    Environment.ExitCode = await AgentStudio.Security.BreakGlassWindowCommand.RunAsync(breakGlassArgs, Console.In, Console.Out);
    return;
}

if (args is [AgentStudio.Security.BreakGlassWindowCommand.RecordFlag, .. var breakGlassRecordArgs])
{
    Environment.ExitCode = await AgentStudio.Security.BreakGlassWindowCommand.RecordAsync(breakGlassRecordArgs, Console.In, Console.Out);
    return;
}

// AGT-3574: restore, decrypt and key creation for installation backups, without starting the host.
if (args is [AgentStudio.Management.StudioBackupCommand.Flag, .. var backupArgs])
{
    Environment.ExitCode = AgentStudio.Management.StudioBackupCommand.Run(backupArgs, Console.Out, Console.Error);
    return;
}

if (args is [AgentStudio.Pipeline.BatchGateInstanceInspection.Command, .. var inspectionArgs])
{
    Environment.ExitCode = AgentStudio.Pipeline.BatchGateInstanceInspection.RunCommand(inspectionArgs, Console.Out);
    return;
}

if (args is ["--durable-local-cli-worker", var durableLocalCliSpec])
{
    Environment.ExitCode = await DurableLocalCliProcess.RunWorkerAsync(durableLocalCliSpec);
    return;
}

// Twelve processors were also the pool minimum during the live stall. A scan
// and synchronous filesystem work can occupy that many workers at once; keep
// 64 ready so health checks and reads can still run while the pool is blocked.
ThreadPool.GetMinThreads(out var workerMinimum, out var completionPortMinimum);
ThreadPool.SetMinThreads(Math.Max(64, workerMinimum), completionPortMinimum);

// Host timeline (AGT-3107): read the clock before anything else so the
// opt-in timeline can report the time from entry to Build().
var hostEntryTimestamp = TimeProvider.System.GetTimestamp();

// Static Serilog logger so DI-less / static contexts (TryReadEnteredLaneAt,
// path + parser helpers, the SilentCatch standard) have a real logger before -
// and independently of - the DI container. CreateBootstrapLogger publishes it
// to Log.Logger immediately and is swapped in place by the fully configured
// logger once the host is built (UseSerilog below). Console sink only for now.
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .MinimumLevel.Override("System.Net.Http.HttpClient.environment-health-checks", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .CreateBootstrapLogger();

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDispatch();
// WebApplicationFactory can use the default environment, so also detect its
// in-process xunit host before loading any machine-specific settings.
var underTestHost = Array.Exists(
    AppDomain.CurrentDomain.GetAssemblies(),
    a => a.GetName().Name?.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) == true);
HostStartupConfiguration.LoadLocalSettings(builder, args, underTestHost);

// Acquire before constructing any writer, initializing durable state, or
// starting Kestrel. The process, including its shutdown work, owns the grant.
long? servingGeneration;
try
{
    servingGeneration = ServingGeneration.Start(builder.Configuration,
        AgentStudio.TaskServer.Contracts.LocalStateRoot.Resolve);
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
    or InvalidDataException or NotSupportedException or System.Text.Json.JsonException or OverflowException
    or AgentStudio.TaskServer.Contracts.LocalStateRootUnavailableException)
{
    Log.Fatal("serving-generation-startup-failed {Reason}", exception.Message);
    await Log.CloseAndFlushAsync();
    Environment.ExitCode = 1;
    return;
}

// AGT-3401: machine-local state (batch gates, gate cache, quota and routing
// state) lives below an absolute local data directory. Resolve it before any
// service touches it and stop here if it cannot be created; earlier versions
// wrote it relative to the working directory, which a container recreate lost.
try
{
    AgentStudio.State.LocalStateStartup.Prepare(
        [Directory.GetCurrentDirectory(), AppContext.BaseDirectory, builder.Configuration["RemoteGate:InstallationRoot"]],
        new Serilog.Extensions.Logging.SerilogLoggerFactory(Log.Logger)
            .CreateLogger("AgentStudio.State.LocalStateStartup"));
}
catch (Exception exception) when (exception is AgentStudio.TaskServer.Contracts.LocalStateRootUnavailableException
    or IOException or UnauthorizedAccessException or InvalidDataException)
{
    Log.Fatal("local-state-startup-failed {Reason}", exception.Message);
    await Log.CloseAndFlushAsync();
    Environment.ExitCode = 1;
    return;
}

builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton<TaskDetailLatencyMetrics>();
builder.Services.AddSingleton<AgentStudio.Review.ReviewObservationStore>();
builder.Services.AddSingleton<AgentStudio.Review.ReviewBaselineService>();
// AGT-3400 S4: shadow review packages. The package subjects live where review
// claims land: the standalone Task Server when the v1 plane is proxied, else
// the monolith's package store. The formation log stays on this instance.
builder.Services.AddSingleton(sp => new AgentStudio.Review.ReviewPackageStore(
    AgentStudio.Pipeline.BatchGateStorageRoot.ForInstance(
        builder.Environment.ContentRootPath, builder.Configuration["TaskRepository"], "review-packages"),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<AgentStudio.Review.IReviewPackageAuthority>(sp =>
    TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
        ? new AgentStudio.Review.TaskServerReviewPackageAuthority(() => sp
            .GetRequiredService<IHttpClientFactory>().CreateClient(TaskServerPlaneProxy.ClientName))
        : new AgentStudio.Review.MonolithReviewPackageAuthority(
            sp.GetRequiredService<AgentStudio.Review.ReviewPackageStore>()));
builder.Services.AddSingleton<AgentStudio.Review.IReviewPackageDeliveryFacts,
    AgentStudio.Review.ReviewPackageDeliveryFacts>();
builder.Services.AddSingleton<AgentStudio.Review.ReviewPackagePlanBuilder>();
builder.Services.AddSingleton<AgentStudio.Review.ReviewPackageFormationService>();
builder.Services.AddSingleton<AgentStudio.Review.ReviewPackageShadowReportService>();
builder.Services.AddSingleton<AgentStudio.Registry.LocalFirstRunRepositoryProbe>();
builder.Services.AddSingleton<AgentStudio.Registry.LocalFirstRunGitSetup>();
builder.Services.AddSingleton<AgentStudio.Registry.ProjectServerCheckoutService>();
builder.Services.AddSingleton<IMonolithOrchestrationApplier, MonolithOrchestrationApplier>();
builder.Services.AddSingleton<EngineBatchAdmission>();
builder.Services.AddSingleton<OrchestrationRolloutStore>();
builder.Services.AddSingleton<MonolithOrchestrationStore>();
builder.Services.AddSingleton<OrchestratorDecisionStore>();
builder.Services.AddSingleton<DecisionRuleVersionStore>();
// Persona team PT-1: built-in catalogue and per-workspace activations.
builder.Services.AddSingleton<AgentStudio.Personas.PersonaCatalogue>(_ => new AgentStudio.Personas.PersonaCatalogue());
builder.Services.AddSingleton<AgentStudio.Personas.SteeringScopeResolver>();
builder.Services.AddSingleton<AgentStudio.Personas.SteeringEvidence>();
builder.Services.AddSingleton<AgentStudio.Personas.SteeringCaseLedger>();
builder.Services.AddSingleton<AgentStudio.Personas.ISteeringProjectRevision, AgentStudio.Personas.GitSteeringProjectRevision>();
builder.Services.AddSingleton<AgentStudio.Personas.ISteeringRevisionHistory, AgentStudio.Personas.GitSteeringRevisionHistory>();
builder.Services.AddSingleton<AgentStudio.Personas.SteeringCaseCards>();
builder.Services.AddSingleton<AgentStudio.Pipeline.ISteeringDeliveryDiff, AgentStudio.Pipeline.GitSteeringDeliveryDiff>();
builder.Services.AddSingleton<AgentStudio.Pipeline.SteeringDeliveryScope>();
builder.Services.AddSingleton<AgentStudio.Personas.PersonaActivationStore>();
builder.Services.AddSingleton<AgentStudio.Personas.PersonaSchedulingService>();
builder.Services.AddSingleton<AgentStudio.Personas.PersonaItemStore>();
builder.Services.AddSingleton<AgentStudio.Personas.PersonaManagerService>();
builder.Services.AddSingleton<AgentStudio.Personas.PersonaProposalLifecycle>();
builder.Services.AddSingleton<AgentStudio.Personas.PersonaReportStore>();
builder.Services.AddSingleton<AgentStudio.Personas.PersonaReportRatingStore>();
builder.Services.AddSingleton<AgentStudio.Personas.OpsPostureSnapshotStore>();
builder.Services.AddSingleton<AgentStudio.Personas.PersonaOccurrenceService>();
builder.Services.AddSingleton<AgentStudio.Personas.PersonaSweepCoordinator>();
builder.Services.AddSingleton<AgentStudio.Personas.FleetDiagnosisGrounds>();
builder.Services.AddSingleton<AgentStudio.Personas.InstallationModelWatch>();
builder.Services.AddSingleton<AgentStudio.Personas.InstallationDuties>();
builder.Services.AddSingleton(sp => new AgentStudio.Personas.InstallationChiefOfStaff(
    sp.GetRequiredService<AgentStudio.Personas.InstallationModelWatch>(), sp.GetRequiredService<AccessSecurityStore>(),
    sp.GetRequiredService<AgentStudio.Personas.PersonaSchedulingService>(), sp.GetRequiredService<DecisionDeskReadModel>(),
    sp.GetRequiredService<DecisionDeskJournal>(), sp.GetRequiredService<OperatorCoordinationStore>(),
    sp.GetRequiredService<AgentStudio.Magazine.MagazineStore>(),
    sp.GetRequiredService<ILogger<AgentStudio.Personas.InstallationChiefOfStaff>>()));
builder.Services.AddSingleton<AgentStudio.Personas.InstallationTeam>();
builder.Services.AddSingleton<AgentStudio.Personas.InstallationOperationsDuty>();
builder.Services.AddSingleton<AgentStudio.Personas.InstallationOperationsSources>();
builder.Services.AddSingleton<IOperatorDecisionFactSource, AgentStudio.Personas.InstallationWardenHandoffs>();
builder.Services.AddSingleton<AgentStudio.Personas.InstallationSpendSources>();
builder.Services.AddSingleton<AgentStudio.Personas.InstallationQualitySources>();
builder.Services.AddSingleton<AgentStudio.Personas.InstallationResearchCards>();
builder.Services.AddSingleton<AgentStudio.Personas.InstallationAssignments>();
builder.Services.AddSingleton<AgentStudio.Personas.InstallationAssignmentModel>();
builder.Services.AddSingleton<AgentStudio.Personas.InstallationAssignmentFacts>();
builder.Services.AddHttpClient(AgentStudio.Personas.InstallationAssignmentModel.ClientName, client =>
    client.Timeout = TimeSpan.FromMinutes(3))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<AgentStudio.Personas.ModelWatchInventory>();
builder.Services.AddSingleton<AgentStudio.Personas.ModelWatchSources>();
builder.Services.AddHttpClient(AgentStudio.Personas.ModelWatchSources.HttpClientName, client =>
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AgentStudio-ModelWatch/1.0"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<AgentStudio.Magazine.WeeklyIssueStore>();
builder.Services.AddSingleton<AgentStudio.Magazine.WeeklyIssueEditor>();
builder.Services.AddSingleton(sp => new AgentStudio.Magazine.DailyLeadArticle(
    sp.GetRequiredService<AgentStudio.Magazine.MagazineStore>(), sp.GetRequiredService<OperatorCoordinationStore>(),
    sp.GetRequiredService<ProjectRegistry>(), sp.GetRequiredService<DecisionDeskPersonSteps>(),
    sp.GetRequiredService<ILogger<AgentStudio.Magazine.DailyLeadArticle>>()));
builder.Services.AddSingleton<AgentStudio.Magazine.WeeklyIssueService>();
builder.Services.AddSingleton<AgentStudio.Magazine.PresenterDeckStore>();
builder.Services.AddSingleton<AgentStudio.Magazine.PresenterDeckEditor>();
builder.Services.AddSingleton<AgentStudio.Magazine.PresenterDeckService>();
builder.Services.AddSingleton<DecisionGroundsCollector>();
builder.Services.AddSingleton<ReviewInputDecisionGateway>();
builder.Services.AddSingleton<ActiveChoiceAdmissionAdapter>();
builder.Services.AddSingleton<IAiOperatorDecisionQueue, AiOperatorDecisionQueue>();
builder.Services.AddSingleton<IAiOperatorTurnDispatcher, AiOperatorTurnDispatcher>();
builder.Services.AddHostedService<MonolithOrchestrationRecoveryService>();
// AGT-3060: reports whether the engine that a transition switched to Engine
// waits for is live; see /healthz/orchestration-engine.
builder.Services.AddSingleton<OrchestrationEngineReadiness>();
builder.Services.AddHostedService<OrchestrationEngineReadinessService>();
// AGT-3218: checks the first engine decisions after a profile switch and rolls
// the profile back when an applied decision lacks its effect.
builder.Services.AddSingleton<EngineApplierEffectProbe>();
builder.Services.AddHostedService<EngineApplierCanaryService>();
var connectorProfile = ConnectorProfile.IsEnabled(builder.Configuration);
builder.Services.AddSingleton<NetworkedLoginAddressHealth>();
builder.Services.AddTaskServerPlaneProxy(builder.Configuration);
builder.Services.AddSingleton<AgentStudio.Runner.ReviewCapabilityBlockerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Runner.ReviewCapabilityBlockerService>());

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 2;
    foreach (var raw in (builder.Configuration["Security:TrustedProxyAddresses"] ?? "")
                 .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        if (!System.Net.IPAddress.TryParse(raw, out var address))
            throw new InvalidOperationException($"Invalid Security:TrustedProxyAddresses entry: {raw}");
        options.KnownProxies.Add(address);
    }
});
// AGT-3230: the networked edge sends a one-year HSTS with includeSubDomains;
// the API's own header must not advertise a weaker policy.
builder.Services.AddOptions<Microsoft.AspNetCore.HttpsPolicy.HstsOptions>().Configure<IConfiguration>((options, configuration) =>
{
    if (!SecurityProfiles.IsNetworked(configuration)) return;
    options.MaxAge = TimeSpan.FromDays(365);
    options.IncludeSubDomains = true;
});
HostStartupConfiguration.ConfigureRequestBodyLimit(builder);

// Default BackgroundServiceExceptionBehavior is StopHost: an unhandled
// exception escaping any HostedService.ExecuteAsync stops the entire host.
// That turned a single faulted runner tick or hosted-service iteration into
// a silent API-down event. Switch to Ignore so the offending service stops
// in isolation and the rest of the API keeps serving while the per-tick
// try/catch (TaskRunnerService) and the UnhandledException recorder above
// surface the cause.
builder.Services.Configure<HostOptions>(o =>
    o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);

// Test-isolation guard (prevention). An integration test that boots
// WebApplicationFactory<Program> must never touch the production task
// workspace or registry. A loaded xunit assembly is the reliable in-process
// test-host signal; if we detect it and TaskRepository still resolves to a
// real (non-temp) workspace, redirect it to an isolated per-run temp dir.
// Everything storage-related (the flat tasks/ tree, the id/ index, and the
// <TaskRepository>/.metadata/projects.json registry) is derived from
// TaskRepository, so this single redirect prevents a test from creating,
// renaming or deleting anything in the live board — the root cause of both
// the atp-orphan-delete-api-tests registry junk and the shared-workspace
// migration corruption. Never fires in production (xunit is not loaded).
if (underTestHost)
{
    var configuredRepo = builder.Configuration["TaskRepository"];
    var tempRoot = Path.GetTempPath().Replace('\\', '/');
    var repoIsIsolated = string.IsNullOrWhiteSpace(configuredRepo)
        || configuredRepo.Replace('\\', '/').Contains(tempRoot, StringComparison.OrdinalIgnoreCase);
    if (!repoIsIsolated)
    {
        var iso = Path.Combine(Path.GetTempPath(), "atp-test-iso-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(iso);
        builder.Configuration["TaskRepository"] = iso;
    }
}

try
{
    AgentStudio.Pipeline.BatchGateStorageRoot.Prepare(
        builder.Environment.ContentRootPath, builder.Configuration["TaskRepository"],
        new Serilog.Extensions.Logging.SerilogLoggerFactory(Log.Logger)
            .CreateLogger("AgentStudio.Pipeline.BatchGateStorageRoot"));
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
{
    Log.Fatal("batch-state-startup-failed {Reason}", exception.Message);
    await Log.CloseAndFlushAsync();
    Environment.ExitCode = 1;
    return;
}

var startupSecurityProfile = SecurityProfiles.ActiveProfile(builder.Configuration);
var publicDemoExecutionProfile = string.Equals(
    startupSecurityProfile,
    SecurityProfiles.PublicDemo,
    StringComparison.OrdinalIgnoreCase);
builder.Services.AddSingleton(new StartupExecutionAdmission(startupSecurityProfile));

// Opt-in boot and shutdown timeline (AGT-3107). Off unless
// AGENT_STUDIO_HOST_TIMELINE or Diagnostics:HostTimeline:Directory names a
// directory; then hosted services are timed by one decorator applied when the
// container is built, and the host appends one JSON line on dispose.
var hostTimeline = HostTimelineRecorder.Create(
    hostEntryTimestamp,
    builder.Configuration,
    TimeProvider.System,
    connectorProfile ? "connector" : startupSecurityProfile,
    builder.Environment.EnvironmentName);
if (hostTimeline.IsEnabled)
{
    var developmentValidation = builder.Environment.IsDevelopment();
    builder.Host.UseServiceProviderFactory(new HostTimelineServiceProviderFactory(
        hostTimeline,
        new ServiceProviderOptions { ValidateScopes = developmentValidation, ValidateOnBuild = developmentValidation }));
}
// AGT-4239: one log line per start-up phase with its elapsed time, and a
// watchdog thread that names any phase still running after 30 seconds, so a
// start-up that never becomes healthy names the phase it is stuck in.
var startupPhases = new StartupPhaseLog(hostTimeline, TimeProvider.System);
builder.Services.AddSingleton<PublicDemoViewerSessionStore>();

// Rolling backend file logger + crash marker (see Services/Diagnostics).
// Built before WebApplication so the process-wide crash handlers below
// can capture the very first throw, even if it lands during DI build.
builder.Services.Configure<BackendFileLoggerOptions>(
    builder.Configuration.GetSection(BackendFileLoggerOptions.SectionName));
var fileLoggerOptions = new BackendFileLoggerOptions();
builder.Configuration.GetSection(BackendFileLoggerOptions.SectionName).Bind(fileLoggerOptions);
if (underTestHost
    && string.IsNullOrWhiteSpace(builder.Configuration[$"{BackendFileLoggerOptions.SectionName}:LogDirectory"]))
{
    fileLoggerOptions.LogDirectory = Path.Combine(
        Path.GetTempPath(),
        "agent-studio-test-host-logs",
        $"{Environment.ProcessId}-{Guid.NewGuid():N}");
}
var fileLogSink = new BackendFileLogSink(fileLoggerOptions);
var crashRecorder = new CrashRecorder(fileLoggerOptions, fileLogSink);
builder.Services.AddSingleton(fileLogSink);
builder.Services.AddSingleton(crashRecorder);
// AGT-3369: a timer tick that runs late is the API's own view of a GC pause
// or a starved thread pool; Operations reads the stalls it records.
builder.Services.AddSingleton<ApiStallDetector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ApiStallDetector>());
// Drop the default MEL providers (Console/Debug/EventSource) so the operator
// sees a single Serilog-formatted console stream rather than two. The rolling
// backend file logger is re-added explicitly and kept alive via Serilog's
// writeToProviders below.
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new BackendFileLoggerProvider(fileLogSink));

// Route Microsoft.Extensions.Logging through Serilog with a Console sink.
// writeToProviders:true keeps every registered MEL provider (the rolling
// BackendFileLoggerProvider above) receiving events, so this is purely
// additive: Serilog console PLUS the existing file log, no instrumentation
// dropped and no behaviour change beyond the console format. The fully
// configured logger also replaces the bootstrap Log.Logger in place, so the
// static SilentCatch standard and other DI-less callers share this config.
// preserveStaticLogger under a test host: parallel WebApplicationFactory
// boots re-run these top-level statements concurrently, and two hosts racing
// to swap-and-freeze the one static bootstrap Log.Logger throw "The logger
// is already frozen" (flaky full-suite failures). Production keeps the
// in-place swap so DI-less callers (SilentCatch) share the configured logger.
builder.Host.UseSerilog((context, services, configuration) =>
{
    configuration
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
        .MinimumLevel.Override("System.Net.Http.HttpClient.environment-health-checks", LogEventLevel.Warning)
        .Enrich.FromLogContext();
    if (underTestHost)
        configuration.WriteTo.Logger(console => console
            .Filter.ByIncludingOnly(TestHostConsoleLogFilter.ShouldWrite)
            .WriteTo.Console());
    else
        configuration.WriteTo.Console();
},
    preserveStaticLogger: underTestHost,
    writeToProviders: true);

// Last-resort safety nets: an uncaught exception in a fire-and-forget Task
// (e.g. CLI output streaming, SignalR fan-out) used to take down the whole API
// silently with an empty stderr. Log them and persist a crash marker so the
// next operator (or Layer 3 review) can find the cause without re-attaching.
// Held in named delegates (not inline lambdas) so a test host can detach them
// on shutdown - WebApplicationFactory<Program> re-runs this entry point on
// every boot, and re-subscribing without ever unsubscribing leaked one handler
// per boot, each pinned to that boot's since-deleted temp log directory. Every
// body is wrapped: UnobservedTaskException is raised on the finalizer thread,
// where an escaping exception is fatal, and even the fallback stderr write can
// throw once the captured pipe is closed at teardown.
EventHandler<UnobservedTaskExceptionEventArgs> onUnobservedTaskException = (_, e) =>
{
    try
    {
        crashRecorder.Record("UnobservedTaskException", e.Exception, isTerminating: false);
        DiagnosticsConsole.Error($"[UnobservedTaskException] {e.Exception}");
    }
    catch (Exception ex) { DiagnosticsConsole.Error($"[UnobservedTaskException] handler failed: {ex.Message}"); }
    // SetObserved only flips a flag on the args and never throws; it stays in a
    // finally so the exception is marked observed even if Record faulted above.
    finally { e.SetObserved(); }
};
UnhandledExceptionEventHandler onUnhandledException = (_, e) =>
{
    try
    {
        if (e.ExceptionObject is Exception ex)
        {
            crashRecorder.Record("UnhandledException", ex, isTerminating: e.IsTerminating);
        }
        DiagnosticsConsole.Error($"[UnhandledException] terminating={e.IsTerminating} {e.ExceptionObject}");
    }
    catch (Exception ex) { DiagnosticsConsole.Error($"[UnhandledException] handler failed: {ex.Message}"); }
};

// ProcessExit fires for any normal CLR teardown - Ctrl+C, parent shell exit,
// SIGTERM, OS-initiated polite shutdown. It does NOT fire for hard kills
// (Process.Kill from outside, TerminateProcess, native crash, OOM-killer).
// By writing a small "shutdown marker" here we close the diagnostic gap:
//   - marker present + last-crash.json absent  -> graceful shutdown
//   - marker absent + last-crash.json present  -> managed exception killed it
//   - both absent                              -> native / external kill (the
//                                                 silent-disappearance case
//                                                 we hit three times on
//                                                 2026-05-15; this is the
//                                                 signal that points us at
//                                                 OS-level or Process.Kill-
//                                                 from-parent investigations
//                                                 rather than wasted time
//                                                 grepping for managed throws).
// The marker file lives next to last-crash.json so a future operator finds
// both in one glance. Failure to write is intentionally swallowed - we are
// already in the host's last-gasp window.
EventHandler onProcessExit = (_, _) =>
{
    try
    {
        var dir = Path.GetFullPath(fileLoggerOptions.LogDirectory);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "last-shutdown.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new
        {
            capturedAt = DateTime.UtcNow.ToString("O"),
            pid = Environment.ProcessId,
            reason = "ProcessExit",
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
    // Last-gasp teardown: log via stderr rather than Serilog, whose console
    // sink may already be flushing/disposed during ProcessExit. DiagnosticsConsole
    // swallows a broken pipe so the exit handler can never throw.
    catch (Exception ex) { DiagnosticsConsole.Error($"[ProcessExit] shutdown-marker write failed: {ex}"); }
    try { fileLogSink.WriteRaw($"{DateTime.UtcNow:O} INFO  Program ProcessExit fired (pid={Environment.ProcessId})"); }
    catch (Exception ex) { DiagnosticsConsole.Error($"[ProcessExit] shutdown-marker log failed: {ex}"); }
};
// Permanent, never-detached safety net: guarantees every unobserved task
// exception is marked observed so the finalizer thread can never rethrow it
// (fatal when DOTNET_ThrowUnobservedTaskExceptions=1, which dev/CI hosts set).
// The per-run handler below still records the exception; it is detached when a
// test host stops, so this closes the window where no subscriber would call
// SetObserved and a finalizing faulted task would abort the whole run.
ProcessGlobalTaskSafety.EnsureUnobservedTaskExceptionsAreObserved();
TaskScheduler.UnobservedTaskException += onUnobservedTaskException;
AppDomain.CurrentDomain.UnhandledException += onUnhandledException;
AppDomain.CurrentDomain.ProcessExit += onProcessExit;

// Boot-time silent-death detector. The handlers above can only witness a
// *managed* death; a StackOverflowException, an OS OOM-kill, or a native PTY
// crash terminates the process before any of them run and leaves the api-log
// to simply stop. By diffing the previous run's startup marker against the
// shutdown / crash markers this names that silent class at the next boot (and
// drops a last-silent-kill.json) instead of leaving the operator staring at a
// log that ends mid-line. Also arms a fresh startup.json for the next boot.
// Runs before DI build so it captures the prior run regardless of what boot
// does next; fully swallowed so diagnostics can never block boot.
// Skip entirely under a test host. WebApplicationFactory<Program> re-runs this
// entry point dozens of times in one process, all sharing/reusing a marker
// directory, and an in-process boot never writes a shutdown marker on dispose
// (ProcessExit only fires at real process teardown). So the classifier reports
// a spurious SilentKill for the prior boot and prints "[startup] previous
// backend run died silently ...". That false line has surfaced as the *reason*
// in test-host crash reports and misdirected triage toward a phantom backend
// death. The detector is a production operational feature - naming how the one
// long-lived backend died between OS-level restarts - and has no meaning across
// ephemeral in-process test boots.
if (!underTestHost)
{
    try
    {
        var previousRun = crashRecorder.ClassifyPreviousRunAndArm();
        if (previousRun.Verdict == PreviousRunVerdict.SilentKill)
            Console.Error.WriteLine(
                $"[startup] previous backend run died silently (pid={previousRun.PreviousPid}, " +
                $"started={previousRun.PreviousStartedAt:O}) — see last-silent-kill.json");
    }
    catch (Exception ex)
    {
        // Boot diagnostics must never block boot; record without rethrowing.
        Log.ForContext("SourceContext", "Program").Warning(ex, "Boot silent-death detector failed");
    }
}

builder.Services.AddSingleton<ClientIdentityStore>();
builder.Services.AddSingleton<AccessSecurityStore>();
builder.Services.AddControlPlaneAudit();
builder.Services.AddOperatorKillSwitch();
builder.Services.AddSecurityPosture();
builder.Services.AddBreakGlassWindows();
builder.Services.AddHostedService<AgentStudio.Diagnostics.LastSeenPersistenceService>();
// AGT-4739: per-route call counts by caller class, seeded once from the audit log.
builder.Services.AddSingleton<AgentStudio.Diagnostics.RouteUsageStore>();
builder.Services.AddSingleton<AgentStudio.Diagnostics.RouteTemplateResolver>();
builder.Services.AddSingleton<AgentStudio.Diagnostics.RouteUsageReportBuilder>();
builder.Services.AddHostedService<AgentStudio.Diagnostics.RouteUsageService>();
builder.Services.AddSingleton<IKeyEncryptionKeySource, ConfiguredKeyEncryptionKeySource>();
builder.Services.AddHttpClient("secret-external", client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<BuiltInSecretStore>();
builder.Services.AddSingleton<SecretBackendSettings>();
builder.Services.AddSingleton<ScopedSecretStore>();
builder.Services.AddSingleton<ISecretStore>(sp => sp.GetRequiredService<ScopedSecretStore>());
builder.Services.AddSingleton<SecretAuditLog>();
builder.Services.AddSingleton<SecretValueScrubber>();
builder.Services.AddSingleton<ISecretProvider, SecretProvider>();
// Redirects stay off: a followed request would lose or leak its App identity.
builder.Services.AddHttpClient("github-app", client => client.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<AgentStudio.TaskServer.Contracts.GitHubApp.IGitHubAppVault>(sp =>
    new AgentStudio.GitHubApp.SecretProviderGitHubAppVault(
        sp.GetRequiredService<ISecretProvider>(), sp.GetRequiredService<AccessSecurityStore>().SecurityFolder));
builder.Services.AddSingleton<AgentStudio.TaskServer.Contracts.GitHubApp.IRegisteredRepositoryCatalog,
    AgentStudio.GitHubApp.ProjectRegistryRepositoryCatalog>();
builder.Services.AddSingleton(sp => new AgentStudio.TaskServer.Contracts.GitHubApp.GitHubAppBroker(
    new AgentStudio.TaskServer.Contracts.GitHubApp.GitHubAppClient(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("github-app"), sp.GetRequiredService<TimeProvider>()),
    sp.GetRequiredService<AgentStudio.TaskServer.Contracts.GitHubApp.IGitHubAppVault>(),
    sp.GetRequiredService<AgentStudio.TaskServer.Contracts.GitHubApp.IRegisteredRepositoryCatalog>(),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton(sp => new AgentStudio.GitHubApp.GitHubAppHostKeys(
    sp.GetRequiredService<AccessSecurityStore>().SecurityFolder));
// Registered before every Git-using hosted service. Its background loop writes
// the first App tokens; integration waits on the readiness without holding startup.
builder.Services.AddSingleton<AgentStudio.GitHubApp.ICredentialLifecycleNotifier, AgentStudio.GitHubApp.CredentialLifecycleNotifier>();
builder.Services.AddSingleton(sp => new AgentStudio.GitHubApp.CredentialLifecycleMonitor(
    Path.Combine(sp.GetRequiredService<AccessSecurityStore>().SecurityFolder, "credential-lifecycle.json"),
    sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<AgentStudio.GitHubApp.ICredentialLifecycleNotifier>()));
builder.Services.AddSingleton(sp => new AgentStudio.GitHubApp.GitHubOperationReceiptStore(
    Path.Combine(sp.GetRequiredService<AccessSecurityStore>().SecurityFolder, "github-operation-receipts.json"),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<AgentStudio.GitHubApp.CredentialInventoryService>();
builder.Services.AddHostedService<AgentStudio.GitHubApp.CredentialLifecycleHostedService>();
builder.Services.AddSingleton<AgentStudio.GitHubApp.GitHubAppHostCredentialReadiness>();
builder.Services.AddHostedService<AgentStudio.GitHubApp.GitHubAppHostCredentialService>();
builder.Services.AddSingleton<SecretProjectKeys>();
builder.Services.AddSingleton<ProjectSecretBindings>();
builder.Services.AddSingleton<ISecretWorkloadLeases, SecretWorkloadLeases>();
builder.Services.AddSingleton<ManagementService>();
// AGT-3574: scheduled, encrypted installation backups with an off-host copy.
builder.Services.AddSingleton<AgentStudio.Management.BackupWritePause>();
builder.Services.AddSingleton<AgentStudio.Management.StudioBackupService>();
builder.Services.AddHttpClient("studio-backup-target", client => client.Timeout = Timeout.InfiniteTimeSpan);
if (!underTestHost && !builder.Environment.IsEnvironment("Test") && !builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<AgentStudio.Management.BackupHostedService>();
builder.Services.AddSingleton<IProviderAuthProvisioner, SshProviderAuthProvisioner>();
builder.Services.AddSingleton<IRunnerLinkProcessLauncher, RunnerLinkProcessLauncher>();
builder.Services.AddSingleton<IRunnerLinkAudit, RunnerLinkAudit>();
builder.Services.AddSingleton<LinkSupervisor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LinkSupervisor>());
builder.Services.AddSingleton<ICodexDeviceAuthTransport, SshCodexDeviceAuthTransport>();
builder.Services.AddSingleton<IClaudeDeviceAuthTransport, SshClaudeDeviceAuthTransport>();
builder.Services.AddSingleton<IProviderSignInAudit, ProviderSignInOperatorFeed>();
builder.Services.AddSingleton<IProviderRenewalJournal, ProviderRenewalTaskServerJournal>();
builder.Services.AddSingleton<CodexSignInCoordinator>();
builder.Services.AddSingleton<ClaudeSignInCoordinator>();
builder.Services.AddSingleton<MigrationStateStore>();
builder.Services.AddSingleton<HostTelemetryStore>();
// AGT-3866: every disk-pressure consumer measures through this probe. The
// process default is the real file system; test projects pin it at module load.
builder.Services.AddSingleton<AgentStudio.TaskServer.Contracts.IHostFilesystemProbe>(
    _ => AgentStudio.TaskServer.Contracts.HostFilesystemProbes.Default);
builder.Services.AddSingleton<ApiHostDiskService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ApiHostDiskService>());
builder.Services.AddSingleton<EnvironmentFlowService>();
builder.Services.AddSingleton<AgentStudio.Persistence.IAtomicJsonFileWriter, AgentStudio.Persistence.AtomicJsonFileWriter>();
builder.Services.AddSingleton<OrchestratorConfigService>();
builder.Services.AddSingleton<WorkspaceManagementService>();
builder.Services.AddSingleton<TaskScannerService>();
builder.Services.AddMemoryCache(options => options.SizeLimit = 64 * 1024 * 1024);
builder.Services.AddSingleton<AgentStudio.Shared.ITaskScanner>(sp => sp.GetRequiredService<TaskScannerService>());
builder.Services.AddSingleton<CliOutputLogMaintenanceService>();
// F45a: workspace / project registries + jobKey resolver. Additive layer;
// not yet load-bearing for the existing lane-folder code paths (F45c).
builder.Services.AddSingleton<AgentStudio.Registry.WorkspaceRegistry>();
builder.Services.AddSingleton<AgentStudio.Registry.ProjectRegistry>();
builder.Services.AddHttpClient("github-project-provisioning", client => client.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<AgentStudio.Registry.IProvisioningCredentialSource,
    AgentStudio.Registry.SecretProvisioningCredentialSource>();
builder.Services.AddSingleton<AgentStudio.Registry.IProjectRepositoryAppCoverage,
    AgentStudio.Registry.ProjectRepositoryAppCoverage>();
builder.Services.AddSingleton<AgentStudio.Registry.IProjectRepositoryCheckout,
    AgentStudio.Registry.GitProjectRepositoryCheckout>();
builder.Services.AddSingleton<AgentStudio.Registry.IProjectRepositoryProvisioner,
    AgentStudio.Registry.GitHubProjectRepositoryProvisioner>();
builder.Services.AddSingleton<AgentStudio.Registry.ComponentRoutingService>();
// AGT-1812: per-workspace default settings store + the two-tier orchestrator
// resolver (project override -> workspace default -> platform constant default).
builder.Services.AddSingleton<AgentStudio.Registry.WorkspaceSettingsService>();
builder.Services.AddSingleton<AgentStudio.Quota.WorkspaceQuotaService>();
builder.Services.AddSingleton<AgentStudio.Registry.OrchestratorDefaultsProvider>();
// Project URLs: read-only repo scan for suggestions + minimal dev-server spawn.
builder.Services.AddSingleton<AgentStudio.Registry.ProjectUrlDetectionService>();
builder.Services.AddSingleton<AgentStudio.Registry.IProjectUrlPortInspector, AgentStudio.Registry.ProjectUrlPortInspector>();
builder.Services.AddSingleton<ProjectUrlDestinationConnector>();
builder.Services.AddSingleton(services => new AgentStudio.Registry.ProjectUrlProcessService(
    services.GetRequiredService<ILogger<AgentStudio.Registry.ProjectUrlProcessService>>(),
    services.GetRequiredService<IHttpClientFactory>(),
    services.GetRequiredService<ProjectUrlDestinationConnector>(),
    services.GetRequiredService<ProjectRegistry>().FindById,
    services.GetRequiredService<AgentStudio.Registry.IProjectUrlPortInspector>(),
    services.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<AgentStudio.Registry.IProjectUrlProcessStarter>(provider =>
    provider.GetRequiredService<AgentStudio.Registry.ProjectUrlProcessService>());
builder.Services.AddSingleton<AgentStudio.Registry.IProjectUrlProcessStopper>(provider =>
    provider.GetRequiredService<AgentStudio.Registry.ProjectUrlProcessService>());
builder.Services.AddSingleton<AgentStudio.Registry.ProjectUrlReadinessService>();
// AGT-2180: bounded HTTP client shared by the readiness probe and the URL
// diagnostics (an unconfigured named client would wait 100 s per probe).
builder.Services.AddHttpClient("project-url-readiness", client =>
{
    client.Timeout = TimeSpan.FromSeconds(3);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AgentStudio-URLPreview/1.0");
}).ConfigurePrimaryHttpMessageHandler(services =>
    services.GetRequiredService<ProjectUrlDestinationConnector>().CreateHandler(request =>
        ProjectUrlDestinationConnector.ResolvePermission(services.GetRequiredService<ProjectRegistry>(),
            services.GetRequiredService<ProjectUrlProcessService>(), request)));
builder.Services.AddHttpClient("project-url-preview", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(services =>
    services.GetRequiredService<ProjectUrlDestinationConnector>().CreateHandler(request =>
        ProjectUrlDestinationConnector.ResolvePermission(services.GetRequiredService<ProjectRegistry>(),
            services.GetRequiredService<ProjectUrlProcessService>(), request)));
builder.Services.AddSingleton<AgentStudio.Registry.ProjectUrlPreviewAccess>();
builder.Services.AddSingleton<AgentStudio.Tasks.TaskKeyResolver>();
builder.Services.AddSingleton<ScreenshotIndexService>();
// F21: per-project write mutex for the lane tree. Must be registered
// before TaskStateMachine / TaskMutationService / TaskAccessService so
// every lane-mutating service can take it as a dependency. See
// docs/system/architecture/runner-lanes/progress-lane-writers.md.
builder.Services.AddSingleton<LaneMutexRegistry>();
// SignalR fanout for fine-grained job mutation events (jobCreated /
// jobUpdated / jobMoved / jobDeleted / jobsReordered). Registered before
// the mutation services so each takes it as a constructor dependency.
// See backend/Services/Jobs/TaskChangeNotifier.cs.
builder.Services.AddSingleton<TaskChangeNotifier>();
builder.Services.AddSingleton<TaskStateMachine>();
builder.Services.AddSingleton<AgentStudio.Pipeline.TaskGateCancellationRegistry>();
builder.Services.AddSingleton<TaskMutationService>();
builder.Services.AddSingleton<ITaskHistoryGitRunner, ProcessTaskHistoryGitRunner>();
// AGT-3318: card-open provenance and source file history read the derived
// source facts on the Task Server; SourceFacts:ReadMode=legacy rolls back.
builder.Services.AddSingleton<AgentStudio.Git.ISourceFactsReader,
    AgentStudio.Git.TaskServerSourceFactsReader>();
builder.Services.AddSingleton<TaskFileHistoryService>();
builder.Services.AddSingleton<ResultVersionStore>();
builder.Services.AddSingleton<LegacyResultHistoryBackfill>();
builder.Services.AddSingleton<ResultHistoryQueryService>();
// Consolidation/merge API + completed-lane audit (Part 1+2 of the
// api-consolidationmerge-api task). All mutations route through
// MergeService / CompletedLaneAuditService; the audit log lives at
// <TaskRepository>/.audit/merges.jsonl. AuditRunStore is in-memory so
// in-flight audit runs are lost on restart (the persistent trail is the
// per-card quality_loop_reopened events in each timeline.jsonl).
builder.Services.AddSingleton<AgentStudio.Tasks.MergeAuditLog>();
builder.Services.AddSingleton<AgentStudio.Tasks.MergeCandidateFinder>();
builder.Services.AddSingleton<AgentStudio.Tasks.MergeService>();
builder.Services.AddSingleton<AgentStudio.Tasks.AcceptanceEvidenceDetector>();
builder.Services.AddSingleton<AgentStudio.Tasks.AuditRunStore>();
builder.Services.AddSingleton<AgentStudio.Tasks.CompletedLaneAuditService>();
builder.Services.AddSingleton<AgentStudio.Tasks.DeliveryClaimSweep>();
builder.Services.AddSingleton<FixtureMigrationService>();
builder.Services.AddSingleton<TaskSessionLog>();
// AGT-4796: one byte budget for the parsed timeline and orchestrator journal tails.
builder.Services.AddSingleton<AgentStudio.Shared.AppendOnlyLogCache>();
builder.Services.AddSingleton<TimelineLog>();
builder.Services.AddSingleton<AgentStudio.Pipeline.OperatorCandidateAuditRepair>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Pipeline.OperatorCandidateAuditRepair>());
builder.Services.AddSingleton<AgentStudio.Pipeline.PublishedGateEvidenceBackfill>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Pipeline.PublishedGateEvidenceBackfill>());
builder.Services.AddSingleton<ProjectThroughputService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.GateSlotUsageTracker>();
builder.Services.AddHostedService<AgentStudio.Pipeline.AuthorCheckProtectedWorkPublisher>();
builder.Services.AddSingleton(sp => new AgentStudio.Pipeline.GateCapacitySettings(
    sp.GetRequiredService<IConfiguration>(),
    Path.Combine(AgentStudio.Pipeline.BatchGateStorageRoot.ForInstance(
        builder.Environment.ContentRootPath, builder.Configuration["TaskRepository"], "settings"),
        "gate-capacity.json"),
    sp.GetRequiredService<AgentStudio.Security.ControlPlaneAuditLog>()));
builder.Services.AddSingleton<AgentStudio.Pipeline.GateDurationHistory>();
builder.Services.AddSingleton(sp => new AgentStudio.Pipeline.PullGateStore(
    AgentStudio.Pipeline.BatchGateStorageRoot.ForInstance(
        builder.Environment.ContentRootPath, builder.Configuration["TaskRepository"], "pull-gates"),
    sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<AgentStudio.Pipeline.GateCapacitySettings>()));
builder.Services.AddSingleton<ProjectCycleTimeService>();
// AGT-4740: run-time breakdowns are computed once per attempt and kept in local state.
builder.Services.AddSingleton(sp => new AgentStudio.Projects.RunTimeStore(
    AgentStudio.Pipeline.BatchGateStorageRoot.ForInstance(
        builder.Environment.ContentRootPath, builder.Configuration["TaskRepository"], "run-time")));
builder.Services.AddSingleton<AgentStudio.Pipeline.PipelineStepRecordedRelay>();
builder.Services.AddSingleton<AgentStudio.Projects.RunTimeRecorder>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Projects.RunTimeRecorder>());
builder.Services.AddSingleton<AgentStudio.Projects.ProjectRunTimeService>();
builder.Services.AddSingleton<ProjectVisualEvidenceService>();
builder.Services.AddSingleton<ProjectGraphDiscoveryService>();
// T2b (ASS-1740): the single per-task read layer. Loads all raw sources
// (detail, session-events, cli-output, timeline ledger) once and projects the
// run timeline + meshed ledger so the /runs and /timeline views stop
// re-parsing the same files independently.
builder.Services.AddSingleton<AgentStudio.Tasks.TaskReader>();
builder.Services.AddSingleton<OrchestratorChatLog>();
builder.Services.AddSingleton<OrchestratorLog>();
builder.Services.AddSingleton<OrchestratorChat>();
builder.Services.AddSingleton<LocalOrchestratorChatPersistence>();
builder.Services.AddSingleton<AgentStudio.Host.OrchestratorContextHubBroadcaster>();
builder.Services.AddSingleton<TaskServerOrchestratorChatPersistence>();
builder.Services.AddSingleton<IOrchestratorChatPersistence>(sp =>
    TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
        ? sp.GetRequiredService<TaskServerOrchestratorChatPersistence>()
        : sp.GetRequiredService<LocalOrchestratorChatPersistence>());
builder.Services.AddSingleton<OrchestratorContextDigestService>();
builder.Services.AddSingleton<OrchestratorTaskPromptContextComposer>();
builder.Services.AddSingleton<OrchestratorWorkbenchPromptContextComposer>();
builder.Services.AddSingleton<RemoteChatWorkBroker>();
builder.Services.AddSingleton<LocalChatUsageTracker>();
builder.Services.AddSingleton<OrchestratorChatService>();
builder.Services.AddSingleton<ProjectChatStore>();
builder.Services.AddSingleton<ProjectChatIndex>();
builder.Services.AddSingleton<ProjectChatMigration>();
builder.Services.AddHostedService<ProjectChatStartupService>();
builder.Services.AddSingleton<OrchestratorRunner>(sp => new OrchestratorRunner(
    sp.GetRequiredService<ILogger<OrchestratorRunner>>(),
    sp.GetService<CliUsageParserRegistry>(),
    sp.GetService<ICliModelRegistry>(),
    sp.GetService<CliOneShotRegistry>()));
builder.Services.AddSingleton<OrchestratorSessionStore>();
builder.Services.AddSingleton<GlobalOrchestratorSessionStore>();
builder.Services.AddSingleton<OrchestratorSessionRegistry>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<OrchestratorChatLegacyMigrationHostedService>();
builder.Services.AddSingleton<OrchestratorTurnService>();
builder.Services.AddSingleton<GlobalOrchestratorBootstrap>();
builder.Services.AddSingleton<WorkspaceSummaryService>();
builder.Services.AddSingleton<AutoReviewPostProcessingQueue>();
builder.Services.AddSingleton<IAutoReviewPostProcessingQueue>(sp =>
    sp.GetRequiredService<AutoReviewPostProcessingQueue>());
builder.Services.AddSingleton<RemoteReviewEvidenceProjectionQueue>();
// AGT-4740: the run-time report records each accepted review next to its evidence projection.
builder.Services.AddSingleton<IRemoteReviewEvidenceProjectionQueue>(sp =>
    new AgentStudio.Projects.RunTimeReviewQueue(
        sp.GetRequiredService<RemoteReviewEvidenceProjectionQueue>(),
        sp.GetRequiredService<AgentStudio.Projects.RunTimeRecorder>()));
builder.Services.AddSingleton<TaskProvenanceService>();
builder.Services.AddSingleton<BoardMergeStatusService>();
builder.Services.AddSingleton<ProjectGitGraphService>();
// AGT-2202: honest git-derived integration verdict for accepted cards (is the
// work actually in develop?). Batched + cached per repo like BoardMergeStatusService.
// AGT-3083: one process-wide Git origin per repository root, published by the
// Git state index and read by every integration lookup.
builder.Services.AddSingleton<GitOriginStore>();
builder.Services.AddSingleton<TaskIntegrationStatusService>();
builder.Services.AddSingleton<AgentStudio.TaskServer.Diagnostics.ManagedCpuSampler>();
builder.Services.AddSingleton<TaskIntegrationRecoveryService>();
builder.Services.AddSingleton<SupersededCommitSweep>();
builder.Services.AddSingleton<RemoteTokenReceiptService>();
builder.Services.AddSingleton<RemoteCompletionAttributionSweep>();
builder.Services.AddSingleton<TaskListGitProjectionCache>();
builder.Services.AddSingleton<OperatorReviewRequeueService>();
// PUB-1: read-only publish-target derivation (repo facts -> Hub badges + task
// chips). PublishTargetService derives + caches per project; TaskPublishableService
// folds the per-task chip signal onto accepted cards (O(projects), no per-card git).
builder.Services.AddSingleton<PublishTargetService>();
builder.Services.AddSingleton<TaskPublishableService>();
builder.Services.AddSingleton<GitHubPublishClient>();
builder.Services.AddSingleton<PublishActionService>();
builder.Services.AddHttpClient("structure-registry", client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<AgentStudio.Management.StructureLibraryService>();
// AGT-3954: the structure projection is cached and refreshed in the background;
// requests and hub subscribers read it, hosts are never asked per request.
builder.Services.AddSingleton<AgentStudio.Management.StructurePlacementSource>();
builder.Services.AddSingleton<AgentStudio.Management.StudioSelfObserver>();
builder.Services.AddSingleton<AgentStudio.Management.StructureDataLocationService>();
builder.Services.AddSingleton<AgentStudio.Management.StructureHistoryBuffer>();
builder.Services.AddSingleton<AgentStudio.Management.StructureRuntimeSampler>();
builder.Services.AddSingleton<AgentStudio.Management.StructureReportCache>();
builder.Services.AddSingleton<AgentStudio.Management.StructureSnapshotService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Management.StructureSnapshotService>());
builder.Services.AddSingleton<AgentStudio.Host.StructureHubBroadcaster>();
builder.Services.AddHostedService<AgentStudio.Management.StructureRegistryRefreshService>();
builder.Services.AddSingleton<AgentStudio.Publishing.IPublishEnvironmentReconciler>(sp =>
    sp.GetRequiredService<PublishActionService>());
builder.Services.AddHostedService<AgentStudio.Publishing.PublishEnvironmentReconciliationService>();
builder.Services.AddSingleton<ProjectDeploymentSummaryService>();
builder.Services.AddSingleton<ProjectEnvironmentService>();
builder.Services.AddSingleton<AgentStudio.Deploy.RunHostDirectory>();
builder.Services.AddSingleton<IHostedVolumeBackupEngine>(sp =>
    sp.GetRequiredService<IConfiguration>()["HostedData:LocalVolumeRoot"] is { Length: > 0 } root
        ? new LocalHostedVolumeBackupEngine(root, Path.Combine(
            sp.GetRequiredService<IConfiguration>()["TaskRepository"] ?? throw new InvalidOperationException("TaskRepository is required."),
            "hosted-volume-archives"), sp.GetRequiredService<ILogger<LocalHostedVolumeBackupEngine>>(),
            sp.GetRequiredService<TimeProvider>())
        : new UnboundHostedVolumeBackupEngine());
builder.Services.AddSingleton<HostedVolumeBackupService>();
builder.Services.AddSingleton<ManagedDatabaseCredentials>();
builder.Services.AddSingleton<ManagedDatabaseAlerts>();
builder.Services.AddSingleton<ManagedDatabaseMetrics>();
if (!publicDemoExecutionProfile && !builder.Environment.IsEnvironment("Test") && !builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<HostedVolumeBackupWorker>();
builder.Services.AddSingleton<AgentStudio.Deploy.ReleaseArtifactRegistry>();
builder.Services.AddSingleton<AgentStudio.Deploy.DeployStore>();
builder.Services.AddSingleton<AgentStudio.Deploy.StudioReleasesService>();
builder.Services.AddSingleton<AgentStudio.Deploy.ObservedInstallation>();
if (!publicDemoExecutionProfile && !builder.Environment.IsEnvironment("Test") && !builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<AgentStudio.Deploy.StudioReleasesWorker>();
builder.Services.AddSingleton<AgentStudio.Deploy.DeployRecordStore>();
builder.Services.AddSingleton<AgentStudio.Deploy.InstanceDeployStore>();
builder.Services.AddSingleton<AgentStudio.Deploy.InstanceDeployService>();
if (!publicDemoExecutionProfile && !builder.Environment.IsEnvironment("Test") && !builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<AgentStudio.Deploy.InstanceDeployWorker>();
builder.Services.AddSingleton<AgentStudio.Deploy.DeployService>();
builder.Services.AddSingleton<AgentStudio.Deploy.DeploySecretReadiness>();
builder.Services.AddSingleton<AgentStudio.QualityStudio.QualityReleaseRangeVerdictClient>();
builder.Services.AddSingleton<AgentStudio.Deploy.ReleaseCandidateGate>();
builder.Services.AddSingleton<AgentStudio.Deploy.IntegrationReleaseService>();
if (!publicDemoExecutionProfile && !builder.Environment.IsEnvironment("Test") && !builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<AgentStudio.Deploy.IntegrationReleaseReconciler>();
builder.Services.AddSingleton<AgentStudio.Deploy.ReleaseCandidateEvidence>();
builder.Services.AddSingleton<AgentStudio.Deploy.RunbookVerifier>();
builder.Services.AddSingleton<AgentStudio.Security.IUserDisplayNames>(sp => sp.GetRequiredService<AccessSecurityStore>());
builder.Services.AddSingleton<AgentStudio.Deploy.RunbookService>();
if (builder.Configuration.GetValue<bool?>("Telemetry:Enabled") == false)
    builder.Services.AddSingleton<AgentStudio.Projects.IOperationsTelemetryReader,
        AgentStudio.Projects.UnavailableOperationsTelemetryReader>();
else
    builder.Services.AddSingleton<AgentStudio.Projects.IOperationsTelemetryReader,
        AgentStudio.Projects.StoreOperationsTelemetryReader>();
builder.Services.AddSingleton<AgentStudio.Projects.ProjectOperationsService>();
builder.Services.AddSingleton<AgentStudio.Deploy.CardPreviewService>();
if (!publicDemoExecutionProfile && !builder.Environment.IsEnvironment("Test") && !builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<AgentStudio.Deploy.CardPreviewSweep>();
if (!publicDemoExecutionProfile && !builder.Environment.IsEnvironment("Test") && !builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<AgentStudio.Deploy.DeploymentInterventionWorker>();
builder.Services.AddSingleton<ProjectPipelineDefinitionService>();
// IP-14: environment health checks run here, in the control plane, not on the app host.
builder.Services.AddHttpClient(NetworkHealthCheckProbe.HttpClientName, client =>
{
    // The probe applies the per-check timeout on the injected clock.
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AgentStudio-HealthCheck/1.0");
}).ConfigurePrimaryHttpMessageHandler(services =>
    // Refuses loopback, link-local, metadata and (without the environment's opt-in) private addresses.
    services.GetRequiredService<HealthCheckConnector>().CreateHandler());
builder.Services.AddSingleton(_ => new HealthCheckConnector());
builder.Services.AddSingleton<IHealthCheckProbe, NetworkHealthCheckProbe>();
builder.Services.AddSingleton<HealthCheckStore>();
builder.Services.AddSingleton<IncidentActions>();
builder.Services.AddSingleton<TelemetryAlertReader>();
builder.Services.AddSingleton<HealthAlerts>();
builder.Services.AddSingleton<IHealthIncidentContext, HealthIncidentContextReader>();
builder.Services.AddHttpClient(IncidentWebhookService.HttpClientName, client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(services =>
    services.GetRequiredService<HealthCheckConnector>().CreateHandler());
builder.Services.AddSingleton<IncidentWebhookService>();
builder.Services.AddSingleton<EnvironmentHealthService>();
// Test hosts never probe the addresses their fixture declarations name.
if (!publicDemoExecutionProfile && !builder.Environment.IsEnvironment("Test") && !builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<EnvironmentHealthWorker>();
builder.Services.AddSingleton<ProjectDeploymentCompiler>();
builder.Services.AddSingleton<TestRunStore>();
builder.Services.AddSingleton<TestRunService>();
// AGT-2717: canonical read-time merge of local + remote review attempts.
builder.Services.AddSingleton<ReviewProjectionService>();
builder.Services.AddSingleton<TaskTransitionService>();
// AGT-3564: Human Review acceptance readiness (a dry run of the completion checks).
builder.Services.AddSingleton<AcceptanceReadinessService>();
builder.Services.AddSingleton<DecisionCardService>();
builder.Services.AddSingleton<DecisionRecordService>();
// Decision cards, apply step and creation paths (Dossier decision-cards D3=C, D5=A).
builder.Services.AddSingleton<DecisionApplyService>();
builder.Services.AddSingleton<DecisionCardRequests>();
builder.Services.AddSingleton<DecisionReminderSweep>();
builder.Services.AddHostedService<DecisionReminderSweepHostedService>();
builder.Services.AddSingleton<DeliveryChainReconciler>();
builder.Services.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<DeliveryChainReconciler>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeliveryChainReconciler>());
builder.Services.AddSingleton<IBatchMoveItemExecutor, BatchMoveItemExecutor>();
builder.Services.AddSingleton<BatchMoveJobCoordinator>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BatchMoveJobCoordinator>());
// Out-of-band task completion (docs/concepts/out-of-band-task-completion.md §3):
// reconciles a task finished outside the runner in one atomic call.
builder.Services.AddSingleton<ExternalCompletionService>();
builder.Services.AddSingleton<TaskWatcherService>();
// Cycle 1: in-memory snapshot of all jobs across watch paths. Reads from
// TaskScannerService.ScanAllJobsRaw on miss, invalidated by TaskWatcherService
// events and by mutation services. Wired into TaskScannerService below via
// SetIndexCache so existing ScanAllJobs callers transparently benefit.
builder.Services.AddSingleton<TaskIndexCache>();
builder.Services.AddHostedService<TaskIndexCacheDiagnosticsService>();
// AGT-4651: periodic census of the largest long-lived collections per owner,
// so slow heap growth names its owner in the backend log.
builder.Services.AddSingleton<AgentStudio.Diagnostics.MemoryFootprintCensus>();
builder.Services.AddSingleton<AgentStudio.Diagnostics.MemoryFootprintCensusService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Diagnostics.MemoryFootprintCensusService>());
// AGT-4744: warns at 70 % of the API's memory limit, before an OutOfMemoryException.
builder.Services.AddSingleton<AgentStudio.Diagnostics.ApiMemoryMonitor>();
// AGT-4798: the byte-budgeted caches the memory monitor reports (ApiMemory:CacheBudgets).
builder.Services.AddSingleton<AgentStudio.Diagnostics.IApiBudgetedCache>(sp => sp.GetRequiredService<GitService>());
builder.Services.AddSingleton<AgentStudio.Diagnostics.IApiBudgetedCache>(sp => sp.GetRequiredService<BoardReadConcurrencyGate>());
builder.Services.AddSingleton<AgentStudio.Diagnostics.IApiBudgetedCache>(sp => sp.GetRequiredService<AgentStudio.Search.GlobalSearchIndexes>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Diagnostics.ApiMemoryMonitor>());
// Board card enrichment shared by the board routes and the persisted board
// (Git facts S5): the persister writes the slim cards of each published
// generation to board-summaries.db, and a cold board read answers from them
// marked restored instead of waiting for the first workspace scan.
builder.Services.AddSingleton<BoardCardProjector>();
builder.Services.AddSingleton<BoardSummaryStore>();
builder.Services.AddSingleton<RestoredBoard>();
builder.Services.AddSingleton<BoardSummaryPersister>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<BoardSummaryPersister>());
// Board read model on the Task Server (pipeline delivery target M1 and M2,
// decision D7 A-B). Board:Source selects workspace, task-server-shadow or
// task-server; the worker mirrors the task index and compares off the request path.
builder.Services.AddSingleton<BoardSourceSettings>();
builder.Services.AddSingleton<BoardShadowLedger>();
builder.Services.AddSingleton<TaskServerBoardClient>();
builder.Services.AddSingleton<TaskServerBoardReader>();
builder.Services.AddSingleton<TaskServerBoardSource>();
builder.Services.AddSingleton<BoardShadowWorker>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<BoardShadowWorker>());
TaskServerBoardClient.AddTaskServerBoardClient(builder.Services, builder.Configuration);
// Task-folder artefacts in the Task Server (AGT-3320, migration M3 and M6,
// decision D9 A). TaskArtifacts:Source selects workspace, task-server-shadow
// or task-server: the mirror copies task files off the request path, release
// card attribution reads the Task Server, and in task-server mode the
// workspace repository is the Task Server's export, never committed here.
builder.Services.AddSingleton<TaskArtifactsSourceSettings>();
builder.Services.AddSingleton<AgentStudio.Deploy.ReleaseCardAttributionSource>();
builder.Services.AddSingleton<TaskFileMirrorWorker>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<TaskFileMirrorWorker>());
builder.Services.AddSingleton<JobStatsMetadataCache>();
// AGT-2703: conditional board reads. TaskSidecarGeneration counts the watcher
// events the task index deliberately drops, and BoardReadSignatureSource folds
// it together with the other board inputs into the ETag the two board reads
// answer If-None-Match with. The watcher binding lives further down, next to
// the other watcher wiring.
builder.Services.AddSingleton<TaskSidecarGeneration>();
builder.Services.AddSingleton<BoardReadSignatureSource>();
builder.Services.AddSingleton<BoardReadConcurrencyGate>();
// TaskAccess layer (ADR-0024 phase 2-4): the typed façade in front of
// TaskScannerService / TaskMutationService / TaskStateMachine /
// TaskTransitionService. Outside callers (endpoints, runner, supervisor)
// resolve ITaskAccess so the lane-folder shape stays inside this layer.
builder.Services.AddSingleton<AgentStudio.TaskAccess.TaskAccessService>();
builder.Services.AddSingleton<AgentStudio.TaskAccess.ITaskAccess>(sp =>
    sp.GetRequiredService<AgentStudio.TaskAccess.TaskAccessService>());
builder.Services.AddSingleton<AgentStudio.TaskAccess.ITaskAccessHost>(sp =>
    sp.GetRequiredService<AgentStudio.TaskAccess.TaskAccessService>());
builder.Services.AddSingleton<CliEnvironment>();
builder.Services.AddSingleton<CodexModelDiscovery>();
builder.Services.AddSingleton<ClaudeModelDiscovery>();
// The per-CLI execution engines: one concrete GenericCliExecutionService per
// CLI, parameterized by a CliBehavior from BuiltInCliBehaviors. Keyed by CLI
// type so the router + the Claude-specific consumers (orchestrator runner,
// session-info endpoint) resolve the exact engine. The log category is kept
// stable (per-CLI) via a named logger so existing log filters still match.
builder.Services.AddKeyedSingleton<GenericCliExecutionService>(CliTypes.Claude, (sp, _) =>
{
    var cli = GenericCliExecutionService.ForClaude(
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("AgentStudio.Cli.ClaudeCliService"),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetService<CliUsageParserRegistry>(),
        sp.GetService<ICliModelRegistry>(),
        sp.GetService<ClaudeModelDiscovery>());
    cli.ModelCalls = sp.GetRequiredService<ModelInvocationPublisher>();
    return cli;
});
builder.Services.AddKeyedSingleton<GenericCliExecutionService>(CliTypes.Codex, (sp, _) =>
{
    var cli = GenericCliExecutionService.ForCodex(
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("AgentStudio.Cli.CodexCliService"),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<CodexModelDiscovery>(),
        sp.GetRequiredService<CliUsageParserRegistry>(),
        sp.GetRequiredService<ICliModelRegistry>());
    cli.ModelCalls = sp.GetRequiredService<ModelInvocationPublisher>();
    return cli;
});
builder.Services.AddKeyedSingleton<GenericCliExecutionService>(CliTypes.Gemini, (sp, _) =>
{
    var cli = GenericCliExecutionService.ForAntigravity(
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("AgentStudio.Cli.AntigravityCliService"),
        sp.GetRequiredService<IConfiguration>());
    cli.ModelCalls = sp.GetRequiredService<ModelInvocationPublisher>();
    return cli;
});
builder.Services.AddSingleton<ClaudeSessionInspector>();
builder.Services.AddSingleton<CliRouter>(sp => new CliRouter(
    sp.GetRequiredKeyedService<GenericCliExecutionService>(CliTypes.Claude),
    sp.GetRequiredKeyedService<GenericCliExecutionService>(CliTypes.Codex),
    sp.GetRequiredKeyedService<GenericCliExecutionService>(CliTypes.Gemini)));
builder.Services.AddSingleton<SessionToTaskIndex>();
builder.Services.AddSingleton<SessionRegistry>();
builder.Services.AddSingleton<ContextUsageParser>();
builder.Services.AddSingleton<SummaryGenerationService>();
// AGT-2850: a delivered remote result is acknowledged as soon as its artefacts
// are durable. The Result summary is a retryable step behind that
// acknowledgement, so a saturated host can no longer turn a finished run into a
// requeued one. ResultSummaryRetryScheduler is the driver that makes an owed
// summary real once the load throttle clears.
builder.Services.AddSingleton<RemoteResultFinalizationService>();
builder.Services.AddSingleton<ResultSummaryRetryScheduler>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ResultSummaryRetryScheduler>());
builder.Services.AddSingleton<PromptCallTelemetryService>();
builder.Services.AddSingleton<RuntimePromptService>();
builder.Services.AddSingleton<VisualQaService>();
builder.Services.AddSingleton<IVisualQaService>(provider => provider.GetRequiredService<VisualQaService>());
builder.Services.AddSingleton<PromptReviewService>();
builder.Services.AddSingleton<PromptAdminService>();
// Instructions family (AGT-4787): one catalogue of prompts, skills, agent docs and charters.
builder.Services.AddSingleton(_ => new AgentStudio.Instructions.InstructionOwnerMap());
builder.Services.AddSingleton<AgentStudio.Instructions.InstructionHistoryService>();
builder.Services.AddSingleton<AgentStudio.Instructions.InstructionCatalogService>();
builder.Services.AddSingleton<TitleGenerationService>();
builder.Services.AddSingleton<PromptEnhancementService>();
builder.Services.AddSingleton<AgentStudio.AdHoc.AdHocUsageRecorder>();
builder.Services.AddSingleton<PickupLockFile>();
builder.Services.AddSingleton<IntegrationLeaseService>();
// RM-3 / ADR-0060: the fenced task-run lease + this backend's runner identity
// back the productive /api/runner/lease API (§8.2C), the prepared successor to
// the disk-backed .pickup-lock.json guard.
builder.Services.AddSingleton<AttemptAuthorityService>();
// AGT-3109: build the archive index after startup so no card-detail read pays for it.
builder.Services.AddHostedService<AttemptArchiveIndexWarmupService>();
builder.Services.AddSingleton<ReviewAttemptTaskLifecycleService>();
builder.Services.AddSingleton<V1ReviewExecutorRegistry>();
// AGT-4753: green review verification results, reused by later reviews of the same tree.
builder.Services.AddSingleton<ReviewVerifyReceiptStore>();
builder.Services.AddSingleton<ReviewClaimUnclaimableLog>();
builder.Services.AddSingleton<ReviewHostPlacementLog>();
builder.Services.AddSingleton<ReviewQueueEvidence>();
builder.Services.AddSingleton<AgentStudio.Watcher.QueueEvidenceProjection>();
builder.Services.AddSingleton<RemoteDispatchRejectionStore>();
builder.Services.AddSingleton<RemoteClaimDecisionLog>();
builder.Services.AddSingleton<RemoteQueueStarvationWatchdog>();
builder.Services.AddSingleton<AutoReviewQueueStagnationWatchdog>();
builder.Services.AddSingleton<ReviewClaimStallRecovery>();
builder.Services.AddSingleton<AdaptiveReviewParallelismAdvisor>();
builder.Services.AddSingleton<CodingYieldAdvisor>();
builder.Services.AddSingleton<ReviewInfrastructureRetryScheduler>();
builder.Services.AddSingleton<ICauseWaitRelease, SchedulerCauseWaitRelease>();
builder.Services.AddSingleton<ICauseWaitMarkerStore, FileCauseWaitMarkerStore>();
builder.Services.AddSingleton<CauseBreakerService>();
builder.Services.AddSingleton<CauseBreakerHostedService>();
builder.Services.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<CauseBreakerHostedService>());
// AGT-2826: the release this process runs is the reference every execution host
// is compared against, so it is resolved once and shared by /api/system/version
// and the host-release drift watchdog.
builder.Services.AddSingleton(sp => BuildIdentity.Load(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(sp => PublishedArtifactSha.Load(
    AppContext.BaseDirectory, sp.GetRequiredService<BuildIdentity>()));
builder.Services.AddSingleton(sp => StableReleaseIdentity.FromBuildIdentity(
    sp.GetRequiredService<BuildIdentity>()));
builder.Services.AddSingleton<HostReleaseDriftWatchdog>();
// AGT-4790: settles completions the server never acknowledged, and alarms on them.
builder.Services.AddSingleton<PendingCompletionRecoveryService>();
builder.Services.AddSingleton<CompletionPendingWatchdog>();
if (!publicDemoExecutionProfile)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<RemoteQueueStarvationWatchdog>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<HostReleaseDriftWatchdog>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<CompletionPendingWatchdog>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AutoReviewQueueStagnationWatchdog>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AdaptiveReviewParallelismAdvisor>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<CodingYieldAdvisor>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ReviewInfrastructureRetryScheduler>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<CauseBreakerHostedService>());
    // AGT-4660: receipts of remote coding attempts that ended without a completion.
    builder.Services.AddHostedService<RemoteAttemptReceiptSweep>();
}
builder.Services.AddSingleton<AgentStudio.Pipeline.IntegrationConflictOwnership>();
builder.Services.AddSingleton(sp => new RunLeaseService(
    sp.GetRequiredService<ILogger<RunLeaseService>>(),
    sp.GetRequiredService<AttemptAuthorityService>(), utcNow: null,
    sp.GetRequiredService<AgentStudio.Pipeline.IntegrationConflictOwnership>()));
builder.Services.AddSingleton(sp => RunnerIdentity.Resolve(sp.GetRequiredService<IConfiguration>()));
// ASS-1729: keep the host awake while >=1 agent run is active. Default ON;
// disable via "KeepAwakeDuringRuns": false. Uses the Windows Power Request API
// on Windows (visible under `powercfg /requests`, system-required only so the
// display may still sleep); a no-op elsewhere. SystemRequired prevents the idle
// sleep timer from firing mid-run; lid-close / manual sleep can still win, which
// the sleep-aware watchdog handles on resume.
builder.Services.AddSingleton<SystemKeepAwake>(sp =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var enabled = cfg.GetValue("KeepAwakeDuringRuns", true);
    AgentStudio.Runner.ISystemPowerRequest request =
        OperatingSystem.IsWindows() ? new WindowsPowerRequest() : new NoopPowerRequest();
    return new SystemKeepAwake(request, enabled);
});
builder.Services.AddSingleton<TaskRunnerService>();
builder.Services.AddSingleton<ITaskCoreRuntime, TaskCoreRuntime>();
builder.Services.AddSingleton<CrashRecoveryDismissalStore>();
builder.Services.AddSingleton<CrashRecoveryService>();
// AGT-3060 (I18): background deciders collect facts and submit them to the AI
// Operator. The OperatorDecision transition switch selects who decides: on
// Monolith (default) the monolith decides in process through the shared
// decision library; on Engine the Orchestrator Engine decides and each
// registered effect applies the receipt through the existing keyed writers.
builder.Services.AddSingleton<AiOperatorDecisionGateway>(sp => AiOperatorDecisionGateway.Deferred(
    sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<MonolithOrchestrationStore>));
builder.Services.AddSingleton<StaleProgressArchiver>();
builder.Services.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<StaleProgressArchiver>());
// Run-Liveness Slice A: the phase-aware "no zombie survives 60s" monitor
// (boot adoption scan + uptime sweep). See
// docs/concepts/run-liveness-and-slot-semantics.md.
builder.Services.AddSingleton<RunLivenessMonitor>();
builder.Services.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<RunLivenessMonitor>());
// Run-Liveness Slice B: the steer-timeout monitor - no steered / NeedsInput card
// waits indefinitely. See docs/concepts/run-liveness-and-slot-semantics.md Rule 2.
builder.Services.AddSingleton<ISteerTimeoutResolver, SteerTimeoutResolver>();
builder.Services.AddSingleton<SteerTimeoutMonitor>();
builder.Services.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<SteerTimeoutMonitor>());
builder.Services.AddSingleton<PickupFailureLog>();
builder.Services.AddSingleton<InfraHaltLog>();
builder.Services.AddSingleton<CrossSlugInfraCircuitBreaker>();
builder.Services.AddSingleton<ProviderLimitRegistry>();
builder.Services.AddSingleton<HumanReviewEscalation>();
builder.Services.AddSingleton<RunTimeoutContinuationService>();
builder.Services.AddSingleton<IAiOperatorEffect, RunTimeoutSalvageEffect>();
// AGT-2870: operator stops for remotely executed runs. The request is parked
// here until the owning runner picks it up on its next lease renewal.
builder.Services.AddSingleton<RemoteRunStopRequestStore>();
builder.Services.AddSingleton<SteeringFeedbackProjection>();
builder.Services.AddSingleton<ProviderRejectionContinuationService>();
builder.Services.AddSingleton<AgentStudio.Management.ProviderRejectionFleetService>();
builder.Services.AddSingleton<AgentMessageBusStore>();
builder.Services.AddSingleton<AgentMessageBusBridge>();
builder.Services.AddHostedService<AgentMessageBusSeedHostedService>();
builder.Services.AddSingleton<ICliModelRegistry, CliModelRegistry>();
builder.Services.AddSingleton<ICliUsageParser, ClaudeUsageParser>();
builder.Services.AddSingleton<ICliUsageParser, CodexUsageParser>();
builder.Services.AddSingleton<CliUsageParserRegistry>();
builder.Services.AddSingleton<BusAggregationCache>();
builder.Services.AddTokenUsage();
builder.Services.AddSingleton<ModelInvocationPublisher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ModelInvocationPublisher>());
// IP-15: OTLP intake and the built-in metrics and logs store per project environment.
builder.Services.AddTelemetryIntake(builder.Configuration.GetValue<bool?>("Telemetry:Enabled") != false);
// Central step-call dispatch: the concrete Claude runner is wrapped by the
// PromptLoggingCliOneShot decorator so every one-shot step prompt (aspects,
// code-review-grade, orchestrator-decision, drift, ...) is captured raw into
// the task's .metadata/prompts.jsonl when the call site sets JobFolderPath +
// StepId. ICliOneShot resolves to the decorator; the registry enumerates it.
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<AgentStudio.Cli.StepPromptLog>();
if (!TaskServerPlaneProxy.IsConfigured(builder.Configuration))
    builder.Services.AddSingleton<AgentStudio.Runner.TaskServerCpuMonitor>();
builder.Services.AddSingleton<AgentStudio.Runner.SystemLoadThrottle>();
builder.Services.AddSingleton<AgentStudio.Runner.ILoadThrottleGate>(sp =>
    sp.GetRequiredService<AgentStudio.Runner.SystemLoadThrottle>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Runner.SystemLoadThrottle>());
builder.Services.AddSingleton<AgentStudio.Cli.ClaudeOneShot>();
builder.Services.AddSingleton<AgentStudio.Cli.CodexOneShot>();
builder.Services.AddSingleton<AgentStudio.Cli.CombinedOneShotJobs>();
builder.Services.AddSingleton<AgentStudio.Cli.ICliOneShot>(sp =>
    new AgentStudio.Cli.PromptLoggingCliOneShot(
        !SecurityProfiles.IsLocal(sp.GetRequiredService<IConfiguration>())
        ? new AgentStudio.Cli.RemoteCliOneShot(CliTypes.Claude,
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<IConfiguration>(),
            sp.GetService<AdHocUsageRecorder>(), combinedJobs:
                TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
                    ? null : sp.GetRequiredService<AgentStudio.Cli.CombinedOneShotJobs>(),
            requestContext: sp.GetRequiredService<IHttpContextAccessor>(),
            modelCalls: sp.GetRequiredService<ModelInvocationPublisher>())
        :
        new AgentStudio.Cli.LoadAwareCliOneShot(
            sp.GetRequiredService<AgentStudio.Cli.ClaudeOneShot>(),
            sp.GetRequiredService<AgentStudio.Runner.ILoadThrottleGate>(),
            sp.GetRequiredService<ILogger<AgentStudio.Cli.LoadAwareCliOneShot>>()),
        sp.GetRequiredService<AgentStudio.Cli.StepPromptLog>()));
builder.Services.AddSingleton<AgentStudio.Cli.ICliOneShot>(sp =>
    new AgentStudio.Cli.PromptLoggingCliOneShot(
        !SecurityProfiles.IsLocal(sp.GetRequiredService<IConfiguration>())
        ? new AgentStudio.Cli.RemoteCliOneShot(CliTypes.Codex,
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<IConfiguration>(),
            sp.GetService<AdHocUsageRecorder>(), combinedJobs:
                TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
                    ? null : sp.GetRequiredService<AgentStudio.Cli.CombinedOneShotJobs>(),
            requestContext: sp.GetRequiredService<IHttpContextAccessor>(),
            modelCalls: sp.GetRequiredService<ModelInvocationPublisher>())
        :
        new AgentStudio.Cli.LoadAwareCliOneShot(
            sp.GetRequiredService<AgentStudio.Cli.CodexOneShot>(),
            sp.GetRequiredService<AgentStudio.Runner.ILoadThrottleGate>(),
            sp.GetRequiredService<ILogger<AgentStudio.Cli.LoadAwareCliOneShot>>()),
        sp.GetRequiredService<AgentStudio.Cli.StepPromptLog>()));
builder.Services.AddSingleton<AgentStudio.Cli.CliOneShotRegistry>();
builder.Services.AddSingleton<CodePatternDriftAnalysisService>();
builder.Services.AddSingleton<AgentStudio.Persistence.IJsonlAppender, AgentStudio.Persistence.JsonlAppender>();
builder.Services.AddSingleton<AgentStudio.Diagnostics.RunnerEventJournal>();
builder.Services.AddSingleton<AgentStudio.DemoReplay.DemoReplayEpochLedger>();
builder.Services.AddSingleton<AgentStudio.Runtime.ProductRuntimeEventStore>();
builder.Services.AddSingleton<AgentStudio.State.SupervisorAdvisoryStore>();
builder.Services.AddSingleton<AgentStudio.State.SupervisorInterventionStore>();
builder.Services.AddSingleton<AgentStudio.Analysis.AnalysisReportStore>();
builder.Services.AddSingleton<AgentStudio.Analysis.RoadmapAlignmentReviewService>();
builder.Services.AddSingleton<AgentStudio.Analysis.SteeringDocsSummaryDriftService>();
builder.Services.AddSingleton<AgentStudio.RegressionRadar.RegressionRadarService>();
builder.Services.AddSingleton<AgentStudio.Drift.DriftReportStore>();
builder.Services.AddSingleton<AgentStudio.Drift.AdrCodeDriftAnalysisService>();
builder.Services.AddSingleton<AgentStudio.Drift.DocsMarketingDriftAnalysisService>();
builder.Services.AddSingleton<AgentStudio.Drift.SpecTaskDriftAnalysisService>();
builder.Services.AddSingleton<AgentStudio.Drift.SoftwareArchitectureDriftAnalysisService>();
builder.Services.AddSingleton<AgentStudio.Drift.ArchitectureElementStateStore>();
builder.Services.AddSingleton<AgentStudio.Drift.DriftPostStepRunner>(sp =>
    ActivatorUtilities.CreateInstance<AgentStudio.Drift.DriftPostStepRunner>(sp,
        sp.GetRequiredService<AgentStudio.Cli.IModelSelectionService>()));
builder.Services.AddSingleton<AgentStudio.Tags.TagRegistryService>();
builder.Services.AddSingleton<AgentStudio.Tags.ITagMaintenanceWorkspace, AgentStudio.Tags.TagMaintenanceWorkspace>();
builder.Services.AddSingleton<AgentStudio.Tags.ITagMaintenanceSynthesis, AgentStudio.Tags.TagMaintenanceSynthesis>();
builder.Services.AddSingleton<AgentStudio.Tags.ITagGoldenSetClassifier, AgentStudio.Tags.TagGoldenSetClassifier>();
builder.Services.AddSingleton<AgentStudio.Tags.TagGoldenSetEvaluator>();
builder.Services.AddSingleton<AgentStudio.Tags.TagMaintenanceService>();
builder.Services.AddSingleton<AgentStudio.Tags.IAutoTagClassifier, AgentStudio.Tags.AutoTagClassifier>();
builder.Services.AddSingleton<AgentStudio.Tags.AutoTaggingService>();
builder.Services.AddSingleton<AgentStudio.Tags.AutoTagCreationWorker>();
builder.Services.AddSingleton<AgentStudio.Tags.AutoTagBackfillQueue>();
if (!builder.Environment.IsEnvironment("Test") && !builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Tags.AutoTagCreationWorker>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Tags.AutoTagBackfillQueue>());
}
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<AgentStudio.Tags.TagMaintenanceWorker>();
builder.Services.AddSingleton<ProjectObservationService>();
builder.Services.AddSingleton<FilesystemLayerSnapshotService>();
builder.Services.AddSingleton<SupervisorInterventionService>();
if (!publicDemoExecutionProfile)
{
    builder.Services.AddHostedService<HardHealthCheckHostedService>();
    builder.Services.AddHostedService<SoftReasoningHostedService>();
    builder.Services.AddHostedService<AutoInterventionHostedService>();
    builder.Services.AddHostedService<MetaCycleHostedService>();
    builder.Services.AddHostedService<OrchestratorPrepHostedService>();
    builder.Services.AddHostedService<ChatNoteHostedService>();
}
builder.Services.AddSingleton<AgentStudio.Pipeline.PipelineExecutionLog>();
builder.Services.AddSingleton<AgentStudio.Pipeline.PipelineHealthDetector>();
builder.Services.AddSingleton<AgentStudio.Pipeline.ResultPushJournal>();
builder.Services.AddSingleton<AgentStudio.Pipeline.PipelineHealthService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.IPipelineHealthSensor>(sp =>
    sp.GetRequiredService<AgentStudio.Pipeline.PipelineHealthService>());
builder.Services.AddSingleton<AgentStudio.Pipeline.IEvidenceFlushAlarm>(sp =>
    sp.GetRequiredService<AgentStudio.Pipeline.PipelineHealthService>());
// AGT-3095: artifact writes refused after settlement raise one alarm per runner.
builder.Services.AddSingleton<AgentStudio.Pipeline.IArtifactUploadAfterSettlementAlarm>(sp =>
    sp.GetRequiredService<AgentStudio.Pipeline.PipelineHealthService>());
builder.Services.AddSingleton(sp => new AgentStudio.Diagnostics.ArtifactUploadAfterSettlementSensor(
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<AgentStudio.Pipeline.IArtifactUploadAfterSettlementAlarm>(),
    sp.GetService<V1ReviewExecutorRegistry>()));
// AGT-3000: clears git locks left by dead git processes before a server-owned write.
builder.Services.AddSingleton<AgentStudio.Git.GitStaleLockGuard>();
builder.Services.AddSingleton<AgentStudio.Git.IntegrationWorktreeStartupLockSweep>();
// AGT-3337: removes ref locks a killed fetch left behind, before a fetch and after a timeout.
builder.Services.AddSingleton<AgentStudio.Git.GitRefLockJanitor>();
builder.Services.AddHostedService(sp =>
    sp.GetRequiredService<AgentStudio.Pipeline.PipelineHealthService>());
builder.Services.AddSingleton<AgentStudio.Pipeline.DeliveryIntegrationQueueBoard>();
builder.Services.AddSingleton<AgentStudio.Tasks.TaskLiveStatusProjection>();
builder.Services.AddSingleton<AgentStudio.Pipeline.IModelEconomyAdvisor,
    AgentStudio.Pipeline.CatalogueModelEconomyAdvisor>();
builder.Services.AddSingleton<AgentStudio.Pipeline.ModelRoutingPolicyRegistry>();
builder.Services.AddSingleton<AgentStudio.Pipeline.BetterCandidateService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.IModelMigrationCatalogSource,
    AgentStudio.Pipeline.EmbeddedModelMigrationCatalogSource>();
builder.Services.AddSingleton<AgentStudio.Pipeline.ModelMigrationCatalogRegistry>();
builder.Services.AddSingleton<AgentStudio.Pipeline.ModelRoutingPolicyStateStore>();
builder.Services.AddSingleton<AgentStudio.Pipeline.IModelRoutingModeProvider>(sp =>
    sp.GetRequiredService<AgentStudio.Pipeline.ModelRoutingPolicyStateStore>());
builder.Services.AddSingleton<AgentStudio.Pipeline.ModelQualificationService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.IPipelineModelCatalogueProvider,
    AgentStudio.Pipeline.CliPipelineModelCatalogueProvider>();
builder.Services.AddSingleton<AgentStudio.Pipeline.PipelineStepEconomyAdvisor>();
builder.Services.AddSingleton<AgentStudio.Pipeline.MergeIntoDevelopRunner>();
builder.Services.AddSingleton(sp => new AgentStudio.Pipeline.BatchGateStore(
    AgentStudio.Pipeline.BatchGateStorageRoot.ForInstance(
        builder.Environment.ContentRootPath, builder.Configuration["TaskRepository"], "batch-gates")));
builder.Services.AddSingleton<AgentStudio.Pipeline.ActiveBatchMemberGuard>();
builder.Services.AddSingleton<AgentStudio.Pipeline.BatchIsolationGuard>();
builder.Services.AddSingleton(sp => new AgentStudio.Pipeline.BatchGateLeaseService(
    AgentStudio.Pipeline.BatchGateStorageRoot.ForInstance(
        builder.Environment.ContentRootPath, builder.Configuration["TaskRepository"], "batch-gate-leases")));
builder.Services.AddSingleton<AgentStudio.Pipeline.RefMutationLeaseService>();
builder.Services.AddSingleton<AgentStudio.Runner.IGateExecutorDirectory>(sp =>
    sp.GetRequiredService<V1ReviewExecutorRegistry>());
builder.Services.AddSingleton(sp => new AgentStudio.Runner.MonolithGateStore(
    sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<AgentStudio.Runner.IGateExecutorDirectory>(),
    sp.GetRequiredService<AgentStudio.Quota.WorkspaceQuotaService>(),
    sp.GetRequiredService<TaskScannerService>()));
// AGT-3055: BatchGate:Execution=claimed opts the batch suite into claimable
// gate work; unset keeps the SSH bridge. The claimed subject lives where runner
// gate claims land: the standalone Task Server when the versioned plane is
// proxied, else the monolith gate store.
AgentStudio.Pipeline.ClaimedBatchGateRunner.Mode(builder.Configuration);
builder.Services.AddSingleton<AgentStudio.Pipeline.IBatchGateSubjectAuthority>(sp =>
    TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
        ? new AgentStudio.Pipeline.TaskServerBatchGateSubjectAuthority(() => sp
            .GetRequiredService<IHttpClientFactory>().CreateClient(TaskServerPlaneProxy.ClientName))
        : new AgentStudio.Pipeline.MonolithBatchGateSubjectAuthority(
            sp.GetRequiredService<AgentStudio.Runner.MonolithGateStore>()));
// DP-S8 (AGT-3171): post-work subjects live where host claims land, the
// standalone Task Server. Without it PostWork:Mode stays off.
builder.Services.AddSingleton(sp => new AgentStudio.Runner.PostWorkSubjectCoordinator(
    sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<ILogger<AgentStudio.Runner.PostWorkSubjectCoordinator>>(),
    TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
        ? new AgentStudio.Runner.TaskServerPostWorkAuthorityClient(() => sp
            .GetRequiredService<IHttpClientFactory>().CreateClient(TaskServerPlaneProxy.ClientName))
        : null));
builder.Services.AddSingleton<AgentStudio.Pipeline.ClaimedBatchGateRunner>();
builder.Services.AddSingleton<AgentStudio.Pipeline.BatchGatePilotService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.GateEconomicsProjection>();
builder.Services.AddSingleton<AgentStudio.Pipeline.PostMergeRunStore>();
builder.Services.AddSingleton<AgentStudio.Pipeline.PostMergeGateScheduler>();
builder.Services.AddSingleton(sp => new AgentStudio.Pipeline.TestQuarantineStore(
    Path.Combine(sp.GetRequiredService<AgentStudio.Pipeline.PostMergeRunStore>().Root, "..", "test-quarantines")));
// SM-4: the operator policy step reads gate evidence to classify stage deploys and promotions (D2).
builder.Services.AddSingleton<AgentStudio.Security.IOperatorGateEvidence, AgentStudio.Security.PostMergeGateEvidence>();
// SM-5: approval requests of T2 operator requests notify the Owner through the operator feed and an optional push link.
builder.Services.AddOperatorApprovals();
builder.Services.AddSingleton<AgentStudio.Personas.ILineGuardianClassifier, AgentStudio.Personas.LineGuardianClassifier>();
builder.Services.AddSingleton(sp => new AgentStudio.Personas.LineGuardianStore(
    Path.Combine(sp.GetRequiredService<AgentStudio.Pipeline.PostMergeRunStore>().Root, "..", "line-guardian"),
    sp.GetRequiredService<AgentStudio.Personas.ILineGuardianClassifier>()));
builder.Services.AddSingleton<AgentStudio.Pipeline.PostMergeIncidentService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.PostMergeModeService>();
// AGT-3965: fast and balanced say visibly when develop gets no post-merge runs.
builder.Services.AddSingleton<AgentStudio.Pipeline.IDevelopCoverageGit, AgentStudio.Pipeline.DevelopCoverageGit>();
builder.Services.AddSingleton<AgentStudio.Pipeline.PostMergeCoverageService>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<AgentStudio.Pipeline.PostMergeCoverageRefresher>();
builder.Services.AddSingleton<AgentStudio.Pipeline.BatchGateAdvisorService>();
builder.Services.AddSingleton<AgentStudio.Operator.BatchTriageReader>();
builder.Services.AddSingleton<AgentStudio.Operator.DeployPreflightService>();
builder.Services.AddSingleton(sp => new AgentStudio.Pipeline.BatchIntegrationReservationService(
    AgentStudio.Pipeline.BatchGateStorageRoot.ForInstance(
        builder.Environment.ContentRootPath, builder.Configuration["TaskRepository"],
        "batch-push-reservations"),
    timeProvider: sp.GetRequiredService<TimeProvider>(),
    alertAfter: TimeSpan.FromMinutes(Math.Clamp(
        builder.Configuration.GetValue<int?>("BatchGate:PendingPushAlertMinutes") ?? 3,
        1, 24 * 60))));
builder.Services.AddSingleton<AgentStudio.GeneratedFiles.FileGenerationIndex>();
builder.Services.AddSingleton<AgentStudio.Pipeline.ProjectPipelineCostService>();
builder.Services.AddSingleton<AgentStudio.Tokens.TokenAnalysisService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.ILintScssRunner,
    AgentStudio.Pipeline.RemoteRequiredLintScssRunner>();
builder.Services.AddHttpClient("quality-studio-analysis", client => client.Timeout = TimeSpan.FromMinutes(5));
builder.Services.AddTransient<AgentStudio.Pipeline.IQualityStudioAnalysisCore>(sp =>
    new AgentStudio.Pipeline.QualityStudioAnalysisCoreAdapter(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("quality-studio-analysis"),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<AgentStudio.QualityStudio.QualityStudioConnectionStore>(),
        sp.GetRequiredService<AgentStudio.Secrets.ISecretProvider>(),
        sp.GetRequiredService<ProjectRegistry>(), sp.GetRequiredService<ProjectSettingsService>(),
        sp.GetRequiredService<ILogger<AgentStudio.Pipeline.QualityStudioAnalysisCoreAdapter>>()));
builder.Services.AddSingleton<AgentStudio.Pipeline.IQualityAnalysisStepRunner,
    AgentStudio.Pipeline.QualityAnalysisStepRunner>();
// AGT-3792: the one gate host health state. Gate transport attempts, the
// orphan sweep and the batch gate report to it; the SSH probe checks an
// unreachable host with backoff instead of a gate run.
builder.Services.AddSingleton<AgentStudio.Pipeline.SshGateHostProbe>();
builder.Services.AddSingleton<AgentStudio.Pipeline.IGateHostProbe>(sp => sp.GetRequiredService<AgentStudio.Pipeline.SshGateHostProbe>());
builder.Services.AddSingleton(sp => new AgentStudio.Pipeline.GateHostOutageMonitor(
    sp.GetRequiredService<TimeProvider>(), sp.GetService<AgentStudio.Pipeline.IGateHostProbe>(),
    sp.GetRequiredService<IConfiguration>().GetValue<int?>(
        AgentStudio.OrchestrationDecisions.GateHostOutagePolicy.UnreachableAfterConfigKey)
        ?? AgentStudio.OrchestrationDecisions.GateHostOutagePolicy.DefaultUnreachableAfterFailures));
builder.Services.AddSingleton<AgentStudio.Pipeline.RemoteGateTransport>();
builder.Services.AddHostedService<AgentStudio.Pipeline.RemoteGateOrphanSweepService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.PullGateTransport>();
builder.Services.AddSingleton<AgentStudio.Pipeline.ConventionalGateTransport>();
builder.Services.AddSingleton<AgentStudio.Pipeline.GateShardTimingStore>();
// AGT-3232: the conventional pull-or-SSH transport stays the primary gate host;
// a subject that declares a sharded suite also spreads shards across
// RemoteGate:ShardHosts (SSH) with a free slot.
builder.Services.AddSingleton<AgentStudio.Pipeline.ShardedRemoteGateTransport>();
// DP-S4: RemoteGate:Transport selects the SSH bridge (default), a claimed
// canary, or claimed merge/promotion/batch gates at the Task Server. An unknown
// mode, or a claimed mode without TaskServer:BaseUrl, fails closed here.
AgentStudio.Pipeline.GateTransportSelectionPolicy.Mode(builder.Configuration,
    TaskServerPlaneProxy.IsConfigured(builder.Configuration));
builder.Services.AddSingleton(sp => new AgentStudio.Pipeline.ClaimedGateCanaryLedger(
    AgentStudio.Pipeline.BatchGateStorageRoot.ForInstance(
        builder.Environment.ContentRootPath, builder.Configuration["TaskRepository"], "claimed-gate-canary"),
    sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<AgentStudio.Pipeline.ClaimedGateTransport>();
builder.Services.AddSingleton<AgentStudio.Pipeline.GateTransportSelector>();
builder.Services.AddSingleton<AgentStudio.Pipeline.IRemoteGateTransport>(services =>
    services.GetRequiredService<AgentStudio.Pipeline.GateTransportSelector>());
builder.Services.AddSingleton(sp => new AgentStudio.Pipeline.GateRunLedger(
    AgentStudio.Pipeline.BatchGateStorageRoot.ForInstance(
        builder.Environment.ContentRootPath, builder.Configuration["TaskRepository"], "gate-run-ledger"),
    logger: sp.GetRequiredService<ILogger<AgentStudio.Pipeline.GateRunLedger>>(),
    structure: sp.GetRequiredService<AgentStudio.Management.StructureHistoryBuffer>()));
builder.Services.AddSingleton<AgentStudio.Pipeline.RemoteBuildTestGateRunner>();
// AGT-3856: while a batch gate runs, at most one other full suite starts.
builder.Services.AddSingleton<AgentStudio.Pipeline.BatchLaneAdmission>(sp =>
    new AgentStudio.Pipeline.BatchLaneAdmission(
        logger: sp.GetRequiredService<ILogger<AgentStudio.Pipeline.BatchLaneAdmission>>()));
builder.Services.AddSingleton<AgentStudio.Pipeline.IBuildTestGateRunner>(sp =>
    new AgentStudio.Pipeline.LedgeredBuildTestGateRunner(
        new AgentStudio.Pipeline.BatchLaneAdmissionGateRunner(
            sp.GetRequiredService<AgentStudio.Pipeline.RemoteBuildTestGateRunner>(),
            sp.GetRequiredService<AgentStudio.Pipeline.BatchLaneAdmission>()),
        sp.GetRequiredService<AgentStudio.Pipeline.GateRunLedger>(),
        sp.GetRequiredService<AgentStudio.Pipeline.BatchGateStore>(),
        sp.GetRequiredService<ILogger<AgentStudio.Pipeline.LedgeredBuildTestGateRunner>>()));
builder.Services.AddSingleton<AgentStudio.Pipeline.PreMainTestGate>();
builder.Services.AddSingleton<AgentStudio.Pipeline.PipelineStepProbeService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.PreDevelopBuildGate>();
builder.Services.AddSingleton<AgentStudio.Pipeline.WikiMaintenancePostStepRunner>();
builder.Services.AddSingleton<AgentStudio.Pipeline.WikiLearningsPostStepRunner>();
// Opt-in AGENTS.md <-> wiki designated-topics sync (AGT-1782): keeps the
// designated-topic pointers consistent and collects each topic's current state.
// Injected into the review orchestrator; default-OFF per project.
builder.Services.AddSingleton<AgentStudio.Pipeline.AgentsWikiSyncPostStepRunner>();
builder.Services.AddSingleton<AgentStudio.Pipeline.IManagedProjectArtifactCommitService,
    AgentStudio.Pipeline.ManagedProjectArtifactCommitService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.ConceptDeliveryPostSteps>();
builder.Services.AddSingleton<AgentStudio.Pipeline.ConceptPromotionService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.OnDemandPostStepService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.WikiTaskCrossReferenceService>();
// Opt-in task-spawner post-step (AGT-2028): relevance judgment + follow-up
// card creation into a configured target project. Injected into the review
// orchestrator; default-OFF per project (ProjectSettings.TaskSpawner + the
// post-task-spawner pipeline-step enable flag).
builder.Services.AddSingleton<AgentStudio.Pipeline.TaskSpawnerPostStepRunner>();
builder.Services.AddSingleton<AgentStudio.Pipeline.FailureInterventionService>();
builder.Services.AddSingleton<AspectRunnerService>();
builder.Services.AddSingleton<RemoteReviewPlanBuilder>();
builder.Services.AddSingleton<RemoteReviewChangeSizeMeter>();
builder.Services.AddSingleton<IntegrationBranchGateReporter>();
builder.Services.AddSingleton<RemotePipelineReviewEvidenceProjector>();
builder.Services.AddSingleton<AgentStudio.Review.CodeReviewStepService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.WorkspaceArtifactPushQueue>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<AgentStudio.Pipeline.WorkspaceArtifactPushWorker>();
builder.Services.AddSingleton<AgentStudio.Pipeline.WorkspaceArtifactCommitService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.WorkspaceRepositoryMaintenanceService>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<AgentStudio.Pipeline.WorkspaceRepositoryMaintenanceWorker>();
// Transition-Committer (WorkspaceEvidence): every successful lane transition
// enqueues an evidence-commit wish (TaskStateMachine.EnqueueEvidence); the
// worker debounces and commits the touched projects/<name> data paths per
// workspace repo off the request path, plus a one-shot boot catch-up. Reuses
// WorkspaceArtifactCommitService's git plumbing and (when Push=true) the
// existing WorkspaceArtifactPushQueue.
builder.Services.AddSingleton<AgentStudio.Pipeline.WorkspaceEvidenceQueue>();
builder.Services.AddSingleton<AgentStudio.Pipeline.WorkspaceEvidenceBatcher>(sp =>
    new AgentStudio.Pipeline.WorkspaceEvidenceBatcher(
        sp.GetRequiredService<AgentStudio.Pipeline.WorkspaceArtifactCommitService>(),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("AgentStudio.Pipeline.WorkspaceEvidence"),
        sp.GetService<TimeProvider>(),
        sp.GetService<AgentStudio.Pipeline.WorkspaceArtifactPushQueue>()));
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<AgentStudio.Pipeline.WorkspaceEvidenceWorker>();
// Intelligente Abbruch-Bewertung (ADR-0032): the post-abort LLM review step.
// Forwarded into ProjectRunner via TaskRunnerService; default-OFF per project.
builder.Services.AddSingleton<AgentStudio.Runner.PostAbortReviewStepService>();
builder.Services.AddSingleton<AutoReviewStatusSnapshot>();
builder.Services.AddSingleton<ReportContentReviewService>();
// AGT-3797: reviews report deliveries in Auto Review while the engine owns it.
builder.Services.AddSingleton<EngineReportReviewService>();
builder.Services.AddSingleton<ReviewDecisionOrchestrator>();
// Keep the review and delivery workers available for runtime profile rollback.
if (!publicDemoExecutionProfile)
    builder.Services.AddOrchestrationExecutionLoops();
// Shadow package formation records review candidates but owns no orchestration transition.
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<AgentStudio.Review.ReviewPackageFormationHostedService>();
// Orchestrator-intake (ready-orchestrator-intake-lane). Off by default per
// project; see ProjectSettings.IntakeEnabled. The hosted service is cheap
// (heuristic only, no LLM) and skips projects that have not opted in.
builder.Services.AddSingleton<IntakeRunner>();
builder.Services.AddSingleton<IAiOperatorEffect, IntakeRoutingEffect>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<IntakeHostedService>();
// AGT-4727: the brief check on every entry into Ready. The entry hook writes a
// pending record only while the worker runs; BriefCheck:Enabled=false turns
// the check off on this host.
builder.Services.AddSingleton<BriefCheckEntry>();
builder.Services.AddSingleton<BriefCheckRunner>();
builder.Services.AddSingleton<BriefCheckService>();
builder.Services.AddSingleton<IAiOperatorEffect, BriefCheckRoutingEffect>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BriefCheckService>());
builder.Services.AddSingleton<AgentStudio.Pipeline.StudioRuntimeReaders>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<AgentStudio.Pipeline.RuntimeCompatibilityStartupCheck>();
builder.Services.AddSingleton(sp => new RuntimeAssetPublication(
    builder.Configuration["RuntimeCompatibility:ArtifactRoot"],
    AgentStudio.Pipeline.BatchGateStorageRoot.ForInstance(builder.Environment.ContentRootPath,
        builder.Configuration["TaskRepository"], "runtime-compatibility-receipts"),
    ct => sp.GetRequiredService<AgentStudio.Pipeline.StudioRuntimeReaders>().ReadAsync(ct), typeof(Program).Assembly));
builder.Services.AddSingleton<GitService>();
// AGT-2832: the Studio-owned worktree every delivery is merged in, so a dirty
// developer checkout can no longer refuse an integration.
builder.Services.AddSingleton<AgentStudio.Git.IntegrationWorktreeProvider>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<GitInventoryRefreshHostedService>();
// AGT-2726: one background Git-derived-state index per repository, change-
// driven (ref-file watcher + Task Server events) with a debounce and a slow
// periodic sweep as a safety net. Request paths (tasks/list, tasks/grouped,
// git/inventory) only ever read this service's last snapshot through
// TaskListGitProjectionCache and GitService.GetProjectInventory.
// AGT-3322: the durable Git fact store (git-facts.db); the indexer is its only writer.
builder.Services.AddSingleton<GitFactStore>();
// AGT-3323 (Git facts S3): reachability per target ref, shared by card
// classification, provenance and the integration view; card reads join the
// facts the indexer publishes through GitCardFactReader and never start Git.
builder.Services.AddSingleton<GitReachabilityIndex>();
builder.Services.AddSingleton<GitCardFactReader>();
builder.Services.AddSingleton<GitStateIndexService>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService(sp => sp.GetRequiredService<GitStateIndexService>());
builder.Services.AddSingleton<ProjectIntegrationViewService>();
builder.Services.AddSingleton<AgentStudio.Search.GlobalSearchIndexes>();
builder.Services.AddSingleton<AgentStudio.Search.GlobalSearchService>();
builder.Services.AddSingleton<ProjectSettingsService>();
builder.Services.AddHttpClient<AgentStudio.Registry.QualityStudioRegistrationService>(client =>
    client.Timeout = TimeSpan.FromSeconds(8));
builder.Services.AddSingleton<AgentStudio.Registry.QualityStudioRegistrationReconciler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Registry.QualityStudioRegistrationReconciler>());
builder.Services.AddSingleton<AgentStudio.QualityStudio.QualityStudioConnectionStore>();
builder.Services.AddHttpClient("quality-studio-integration", client => client.Timeout = TimeSpan.FromSeconds(3));
builder.Services.AddSingleton<AgentStudio.QualityStudio.QualityStudioRevokeOutbox>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.QualityStudio.QualityStudioRevokeOutbox>());
builder.Services.AddSingleton<AgentStudio.QualityStudio.QualityChangeReviewOutbox>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.QualityStudio.QualityChangeReviewOutbox>());
builder.Services.AddSingleton<ProjectRepositoryVisibility>();
builder.Services.AddSingleton<ProjectRepositoryVisibilitySync>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ProjectRepositoryVisibilitySync>());
// AGT-3412: the readiness report of the operations page and the move tool.
builder.Services.AddSingleton<AgentStudio.Readiness.IReadinessGit, AgentStudio.Readiness.ProcessReadinessGit>();
builder.Services.AddSingleton<AgentStudio.Readiness.ReadinessGitFacts>();
builder.Services.AddSingleton<AgentStudio.Readiness.ServerReadinessCollector>();
builder.Services.AddSingleton(sp => new AgentStudio.Readiness.ServerReadinessMonitor(
    sp.GetRequiredService<AgentStudio.Readiness.ServerReadinessCollector>().CollectAsync,
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<AgentStudio.Readiness.ServerReadinessMonitor>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Readiness.ServerReadinessMonitor>());
builder.Services.AddSingleton<AgentStudio.ExecutionPreparation.ProjectDefinitionProposalService>();
builder.Services.AddSingleton<GitCleanupService>();
builder.Services.AddSingleton<BranchRetentionEvidenceWriter>();
builder.Services.AddSingleton<GitBranchRetentionService>();
builder.Services.AddSingleton<ArchivedResultRefPruner>();
// AGT-2794 stale-branch sweep: the all-namespace classification, report, and
// operator-confirmed reclamation that the event-driven path cannot reach.
builder.Services.AddSingleton<BranchSweepReportStore>();
builder.Services.AddSingleton<BranchSweepService>();
// Event-driven counterpart to the periodic sweep above: fired from the
// integration, archive, and promotion transitions (RemoteDeliveryIntegrationCoordinator
// for live deliveries plus the legacy AcceptedIntegrationWorker, TaskTransitionService,
// and the /api/git/branch-reclaim/promotion endpoint).
// Same GitRetention:Enabled settings gate as GitBranchRetentionHostedService.
builder.Services.AddSingleton<BranchReclaimTriggerService>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<GitBranchRetentionHostedService>();
// Keep host validation available for the trusted local profile. Networked and
// public-demo profiles must never run delivered build commands in the API.
builder.Services.AddSingleton<IBuildCommandRunner>(sp =>
    SecurityProfiles.IsLocal(sp.GetRequiredService<IConfiguration>())
        ? new ProcessBuildCommandRunner()
        : new RemoteRequiredBuildCommandRunner());
builder.Services.AddSingleton<BuildProfileValidationService>();
// Completed-job auto-push runs off the request path: TaskTransitionService
// enqueues here on the move to 6-completed (instant), CompletedPushWorker
// drains and performs the git push, CompletedPushBackstopHostedService is the
// periodic safety net for missed / shutdown-dropped pushes.
builder.Services.AddSingleton<CompletedPushQueue>();
if (!publicDemoExecutionProfile)
{
    builder.Services.AddHostedService<CompletedPushWorker>();
    builder.Services.AddHostedService<CompletedPushBackstopHostedService>();
}
// Accepted integration is a transactional two-stage background chain. Accept
// keeps the card in Human Review with phase=integrating and enqueues merge +
// gate here. Only successful integration moves it to Completed; failures return
// it to ordinary Human Review with durable evidence. Both queues are latency
// optimizations; the backstops recover from phase and pipeline facts. Remote
// deliveries use the same merge runner before Human Review.
builder.Services.AddSingleton<AgentStudio.Pipeline.AcceptedIntegrationQueue>();
builder.Services.AddSingleton<AcceptedIntegrationInventorySweep>();
builder.Services.AddSingleton<HistoricalIntegrationVerificationSweep>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<AgentStudio.Pipeline.AcceptedIntegrationWorker>();
builder.Services.AddSingleton<AgentStudio.Pipeline.IntegrationAgentRoundService>();
builder.Services.AddSingleton<AgentStudio.Pipeline.RemoteDeliveryIntegrationCoordinator>();
builder.Services.AddSingleton<AgentStudio.Pipeline.IntegrationPushQueue>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<AgentStudio.Pipeline.IntegrationPushWorker>();
// The channel is intentionally in-memory. Durable phase and pipeline facts
// recover both an interrupted accept transaction and a successful merge whose
// queued origin push was dropped by restart.
builder.Services.AddSingleton<AgentStudio.Pipeline.AcceptedIntegrationBackstopHostedService>();
builder.Services.AddSingleton<IntegrationGenerationReconcileSweep>();
builder.Services.AddSingleton<AcceptanceRailHostedService>();
builder.Services.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<AcceptanceRailHostedService>());
// AGT-2824: a gate environment failure rolls the merge back and says it will
// be retried. The accepted-integration backstop only re-drives accepted cards
// and the acceptance rail only reacts to conflict-skipped, so the bounded
// ladder that actually performs that retry lives in its own service. It replays
// the integration for the unchanged delivery SHA and never starts a review.
builder.Services.AddSingleton<AgentStudio.Pipeline.GateEnvironmentRetryService>();
builder.Services.AddSingleton<IAiOperatorEffect>(sp =>
    sp.GetRequiredService<AgentStudio.Pipeline.GateEnvironmentRetryService>());
// AGT-3009: a red merge gate is classified (environment, product, integration
// branch, undecidable) and routed by the delivery-chain reconciler before it may
// park. The fingerprint counter is the Task Server store the cause breaker reads.
builder.Services.AddSingleton<AgentStudio.Pipeline.IGateFailureFingerprintCounter,
    AgentStudio.Pipeline.TaskServerGateFailureFingerprintCounter>();
builder.Services.AddSingleton<AgentStudio.Pipeline.GateFailureRouter>();
// AGT-2849: a build gate that never reached a verdict left an un-gated merge on
// the integration branch, and the next delivery merged on top of it. Startup
// recovery rolls that branch back to the exact pre-merge tip (or resumes the
// merge when a durable verdict for that exact SHA exists) before the merge gate
// opens for new work, and hands the affected cards to the ladder above.
// The hosted repair constructor closes the shared singleton's admission.
// Merge and push await its repository completion signals; registration order
// and yielding are not readiness guarantees.
builder.Services.AddSingleton<AgentStudio.Pipeline.InterruptedIntegrationGateRecoveryService>();
// AGT-4239: Git-backed commit and attribution repairs run after the host has
// started and keep only integration and push admission closed until they end.
builder.Services.AddSingleton<AgentStudio.Pipeline.StartupRepairAdmission>();
if (!publicDemoExecutionProfile)
{
    builder.Services.AddHostedService<AgentStudio.Pipeline.InterruptedIntegrationGateRecoveryHostedService>();
    builder.Services.AddHostedService(sp =>
        sp.GetRequiredService<AgentStudio.Pipeline.AcceptedIntegrationBackstopHostedService>());
    builder.Services.AddHostedService<AgentStudio.Pipeline.IntegrationPushBackstopHostedService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AcceptanceRailHostedService>());
    builder.Services.AddHostedService<AcceptanceCandidateObserver>();
    builder.Services.AddHostedService<AgentStudio.Pipeline.GateEnvironmentRetryHostedService>();
}
// AGT-3011: the fix-round, gate-triage and salvage sweeps that used to run from
// an operator shell loop. One supervised tick, the shared per-card round
// budget, per-project pause in project settings, projection next to pipeline
// health. The failure-continuation service is shared with the failure panel.
builder.Services.AddSingleton<TaskFailureContinuationService>();
builder.Services.AddSingleton<IOperatorSweepGateFacts, OperatorSweepGateFacts>();
builder.Services.AddSingleton<IOperatorSweepActions, OperatorSweepActions>();
builder.Services.AddSingleton<OperatorSweepService>();
builder.Services.AddSingleton<IOperatorSweepRunner>(sp => sp.GetRequiredService<OperatorSweepService>());
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<OperatorSweepHostedService>();
// Global Orchestrator Watcher (orchestrator-waechter dossier §10, W1+W2):
// detector sweep + ticket-proposal drafting. Off by default (Watcher:Enabled),
// same convention as Supervisor:SoftReasoningEnabled - it drafts real task
// cards, so a workspace opts in explicitly.
builder.Services.AddSingleton<AgentStudio.Watcher.WatcherCaseStore>();
builder.Services.AddSingleton<AgentStudio.Watcher.WatcherProposalStore>();
builder.Services.AddSingleton<AgentStudio.Watcher.WatcherSuppressionStore>();
builder.Services.AddSingleton<AgentStudio.Watcher.WatcherContingentService>();
builder.Services.AddSingleton<AgentStudio.Watcher.WatcherCaseEngine>();
builder.Services.AddSingleton<AgentStudio.Watcher.WatcherEvidencePackBuilder>();
builder.Services.AddSingleton<AgentStudio.Watcher.WatcherAnalysisService>();
builder.Services.AddSingleton<AgentStudio.Watcher.WatcherProposalDraftingService>();
builder.Services.AddSingleton<AgentStudio.Watcher.WatcherActivityProjector>();
builder.Services.AddSingleton<AgentStudio.Watcher.IWatcherSignalProbe, AgentStudio.Watcher.HygieneDescriptorProbe>();
builder.Services.AddSingleton<AgentStudio.Watcher.IWatcherSignalProbe, AgentStudio.Watcher.IntegrationFailureRepetitionProbe>();
builder.Services.AddSingleton<AgentStudio.Watcher.IWatcherSignalProbe, AgentStudio.Watcher.TaskLaneIntegrationContradictionProbe>();
builder.Services.AddSingleton<AgentStudio.Watcher.IWatcherSignalProbe, AgentStudio.Watcher.QuotaProbeSignalProbe>();
builder.Services.AddSingleton<AgentStudio.Watcher.IWatcherSignalProbe, AgentStudio.Watcher.OperationalStallProbe>();
builder.Services.AddSingleton<AgentStudio.Watcher.WatcherHostedService>();
if (!publicDemoExecutionProfile)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Watcher.WatcherHostedService>());
    builder.Services.AddHostedService<AgentStudio.Personas.InstallationAssignmentRunner>();
}
// Operator agent level OP-2: the decision stream publishes facts the
// sources below already hold as typed events, and keeps the installation's
// one watcher lease. It moves no card; transition rules stay in
// orchestration-decisions.
builder.Services.AddSingleton(sp => OperatorDecisionOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<OperatorCoordinationStore>();
builder.Services.AddOperatorAdmission(builder.Configuration);
builder.Services.AddHostedService(sp => new AgentStudio.TaskServer.OperatorCaseRetentionService(
    () => sp.GetRequiredService<OperatorCoordinationStore>().LocalOperatorCases,
    sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<AgentStudio.TaskServer.OperatorCaseRetentionService>>()));
// MAG-1: magazine articles and their revisions under <TaskRepository>/.magazine.
builder.Services.AddSingleton<AgentStudio.Magazine.MagazineStore>();
builder.Services.AddSingleton<AgentStudio.Magazine.ModelCallUsageReports>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Magazine.ModelCallUsageReports>());
builder.Services.AddSingleton<AgentStudio.Magazine.MagazineReadStateStore>();
builder.Services.AddSingleton<AgentStudio.Magazine.MagazineOwnerNotifications>();
builder.Services.AddSingleton<AgentStudio.Magazine.AcceptedResearchArticlePublisher>();
if (!publicDemoExecutionProfile && !underTestHost)
    builder.Services.AddHostedService<AgentStudio.Magazine.AcceptedResearchPublicationRecovery>();
builder.Services.AddSingleton(sp => new OperatorDecisionLog(
    OperatorDecisionOptions.Folder(sp.GetRequiredService<IConfiguration>()),
    sp.GetRequiredService<OperatorDecisionOptions>().Retention, sp.GetRequiredService<TimeProvider>(),
    sp.GetService<ILogger<OperatorDecisionLog>>()));
builder.Services.AddSingleton(sp => new WatcherLeaseService(
    OperatorDecisionOptions.Folder(sp.GetRequiredService<IConfiguration>()),
    sp.GetRequiredService<OperatorDecisionOptions>(), sp.GetRequiredService<OperatorDecisionLog>(),
    sp.GetRequiredService<ControlPlaneAuditLog>(), sp.GetRequiredService<TimeProvider>(),
    sp.GetService<ILogger<WatcherLeaseService>>()));
builder.Services.AddSingleton<IOperatorDecisionFactSource, OperatorHostModelFactSource>();
builder.Services.AddSingleton<CapacityIdleTracker>();
builder.Services.AddSingleton<CodingCapacityService>();
builder.Services.AddSingleton<CodingCapacityWaitReader>();
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => sp.GetRequiredService<CodingCapacityService>());
builder.Services.AddSingleton<OverlapPredictionLedger>();
builder.Services.AddSingleton<OverlapDispatchGuard>();
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorOverlapFactSource(
    sp.GetRequiredService<OverlapDispatchGuard>(), sp.GetRequiredService<TaskScannerService>(),
    sp.GetRequiredService<ProjectSettingsService>()));
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorTaskFactSource(
    () => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard()?.Live,
    task => sp.GetRequiredService<TaskRunnerService>().GetQuotaFallbackForJob(task.Id, task.ProjectName)
        ?? task.QuotaFallback));
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorReviewRetryFactSource(
    () => sp.GetRequiredService<AttemptAuthorityService>().ScheduledReviewInfrastructureRetries(),
    () => sp.GetRequiredService<ReviewInfrastructureRetryScheduler>().TickFailed,
    sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorWatcherCaseFactSource(
    sp.GetRequiredService<AgentStudio.Watcher.WatcherCaseStore>(), sp.GetRequiredService<IConfiguration>()["TaskRepository"]));
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorBatchGateFactSource(
    sp.GetRequiredService<AgentStudio.Pipeline.BatchGateStore>(),
    sp.GetRequiredService<AgentStudio.Pipeline.BatchGatePilotService>()));
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorPendingPushFactSource(
    sp.GetRequiredService<AgentStudio.Pipeline.BatchIntegrationReservationService>(),
    // The card key comes from the published board, like the task facts
    // above, so a sweep never refreshes the task index.
    jobId => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard()?.Live is { } live
        && TaskScannerService.FindMatches(live, jobId, null) is [var task, ..]
        ? OperatorDecisionFacts.CardKey(task) : null));
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorBlockedPublicationFactSource(
    () => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard()?.Live,
    task => sp.GetRequiredService<AgentStudio.Pipeline.PipelineExecutionLog>().Read(task.FolderPath)?.Steps
        .LastOrDefault(step => step.StepId == AgentStudio.Pipeline.PipelineCatalogue.MergeIntoDevelopStepId)));
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorProviderLimitFactSource(
    sp.GetRequiredService<ProviderLimitRegistry>(), sp.GetRequiredService<AgentStudio.Cli.ModelSelectionLedger>(),
    sp.GetRequiredService<AgentStudio.Cli.QuotaService>()));
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorGateHostFactSource(
    sp.GetRequiredService<AgentStudio.Pipeline.GateHostOutageMonitor>(),
    sp.GetRequiredService<AgentStudio.Pipeline.BatchGateStore>()));
builder.Services.AddSingleton<IOperatorDecisionFactSource, OperatorIntegrationConflictHoldFactSource>();
builder.Services.AddSingleton<IOperatorDecisionFactSource, OperatorReviewHostDriftFactSource>();
builder.Services.AddSingleton<IOperatorDecisionFactSource, OperatorHostDiskFactSource>();
builder.Services.AddSingleton<IOperatorDecisionFactSource, AgentStudio.Tasks.ArchiveRequestFactSource>();
builder.Services.AddSingleton<OperatorPressureReader>();
// Resolved per read: the deploy fact titles a job by the Deploy area's names (AGT-3987).
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorDeployFactSource(
    sp.GetRequiredService<AgentStudio.Quota.WorkspaceQuotaService>(), sp.GetRequiredService<ProjectRegistry>(),
    project => sp.GetRequiredService<AgentStudio.Deploy.DeployStore>().JobLabels(project)));
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorPostMergeCoverageFactSource(
    () => sp.GetRequiredService<AgentStudio.Pipeline.PostMergeCoverageService>().Missing()));
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorPostMergeRedIncidentFactSource(
    () => sp.GetRequiredService<ProjectRegistry>().List().Where(project => !project.Archived)
        .Select(project => (project.DisplayName,
            sp.GetRequiredService<AgentStudio.Pipeline.PostMergeRunStore>().Read(project.Id))),
    (project, cardId) => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard()?.Live is { } live
        && TaskScannerService.FindMatches(live.Where(task => string.Equals(task.ProjectName, project,
            StringComparison.OrdinalIgnoreCase)), cardId, null) is [var task, ..]
        ? OperatorDecisionFacts.CardKey(task) : null,
    () => sp.GetRequiredService<ProjectRegistry>().List().Where(project => !project.Archived)
        .Select(project => (project.DisplayName, sp.GetRequiredService<AgentStudio.Personas.LineGuardianStore>().Read(project.Id))),
    cardState: (project, cardId) => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard()?.Live is { } live
        && TaskScannerService.FindMatches(live.Where(task => string.Equals(task.ProjectName, project,
            StringComparison.OrdinalIgnoreCase)), cardId, null) is [var task, ..] ? task.State : null));
builder.Services.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorEnvironmentIncidentFactSource(
    sp.GetRequiredService<HealthCheckStore>(),
    () => sp.GetRequiredService<TaskScannerService>().GetWatchPaths().Select(path => path.Name),
    (project, cardId) => sp.GetRequiredService<EnvironmentHealthService>().CardKey(project, cardId)));
builder.Services.AddSingleton<OperatorAttentionDismissals>();
builder.Services.AddSingleton<OperatorAttentionReadModel>();
builder.Services.AddSingleton<DecisionDeskReadModel>();
builder.Services.AddSingleton<DecisionDeskPersonSteps>();
builder.Services.AddSingleton<DecisionDeskGapTransfer>();
builder.Services.AddSingleton<DecisionDeskReceiptStore>();
builder.Services.AddSingleton<DecisionDeskJournal>();
builder.Services.AddSingleton<DecisionDeskActions>();
builder.Services.AddSingleton<AcceptanceDispositionAdapter>();
builder.Services.AddSingleton<OperatorDecisionPublisher>();
if (!publicDemoExecutionProfile)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OperatorDecisionPublisher>());
    builder.Services.AddSingleton<AgentStudio.Personas.IFleetOperatorFacts, AgentStudio.Personas.FleetOperatorFacts>();
    builder.Services.AddSingleton<AgentStudio.Personas.FleetOperatorScope>();
    builder.Services.AddSingleton<AgentStudio.Personas.FleetOperatorJournal>();
    builder.Services.AddHostedService<AgentStudio.Personas.FleetOperatorSubscriber>();
    builder.Services.AddHostedService<AgentStudio.Personas.SteeringCaseSubscriber>();
}
// AGT-3207: the AI Operator acts on the stall events (A0/A1), proposes A2
// actions and never takes A3 ones; receipts, follow-up checks, rate limits.
builder.Services.AddSingleton<AgentStudio.Watcher.StallInterventionStore>();
builder.Services.AddSingleton<AgentStudio.Watcher.ProviderRouteExclusions>();
builder.Services.AddSingleton<AgentStudio.Watcher.IHostAdmissionControl, AgentStudio.Watcher.ClientIdentityAdmissionControl>();
builder.Services.AddHttpClient(AgentStudio.Watcher.OperationsServerRestartControl.HttpClientName,
    client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<AgentStudio.Watcher.IServiceRestartControl, AgentStudio.Watcher.OperationsServerRestartControl>();
builder.Services.AddSingleton<AgentStudio.Security.HostCertificateAuthority>();
builder.Services.AddSingleton<AgentStudio.Watcher.IServiceWorkload, AgentStudio.Watcher.ServiceWorkloadReader>();
builder.Services.AddSingleton<AgentStudio.Watcher.IProviderRouteControl, AgentStudio.Watcher.ReviewProviderRouteControl>();
builder.Services.AddSingleton<AgentStudio.Watcher.IBatchGateControl, AgentStudio.Watcher.BatchGateInterventionControl>();
builder.Services.AddSingleton<AgentStudio.Watcher.IContinuationControl, AgentStudio.Watcher.DeliveryContinuationControl>();
builder.Services.AddSingleton<AgentStudio.Watcher.StallInterventionFactsBuilder>();
builder.Services.AddSingleton<AgentStudio.Watcher.StallInterventionReceipts>();
builder.Services.AddSingleton<AgentStudio.Watcher.StallInterventionEffect>();
builder.Services.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<AgentStudio.Watcher.StallInterventionEffect>());
builder.Services.AddSingleton<AgentStudio.Watcher.StallInterventionService>();
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<AgentStudio.Watcher.StallInterventionHostedService>();
// Periodic reap of orphaned CLI process trees (codex/node) that a finished or
// crashed run left behind. Closes the days-long accumulation gap the startup
// reaper alone cannot: those survivors hold job-folder handles and wedge the
// next lane move with "file in use by another process".
if (!publicDemoExecutionProfile)
{
    builder.Services.AddHostedService<OrphanReaperHostedService>();
    builder.Services.AddHostedService<CleanContextRetentionHostedService>();
}
// Runtime stale-progress sweep. The boot sweep handles already-stuck
// 3-progress folders; this closes the gap where a folder crosses the resume
// window while the backend stays up.
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<StaleProgressSweepHostedService>();
// Runtime run-liveness sweep (Run-Liveness Slice A). Demotes a 3-progress card
// within the 60s budget when its owning run dies while the backend stays up;
// the boot adoption scan below handles zombies already present at startup.
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<RunLivenessMonitorHostedService>();
// Runtime steer-timeout sweep (Run-Liveness Slice B). Resolves an unanswered
// steer / NeedsInput wait (auto-answer from the task context, else a blocked
// escalation) within timeout + one interval, so a steered card never hangs for
// hours the way 2062/2067/2068 did on 2026-07-10.
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<SteerTimeoutMonitorHostedService>();
// AGT-2492 Wiedervorlage sweep. Parked cards carry a machine-readable blocker;
// this re-checks those conditions so a card whose infrastructure precondition
// was cleared is reported instead of sitting unnoticed (AGT-2220 lost four days
// exactly that way). The AI Operator decides a bounded watchdog recall.
builder.Services.AddSingleton<AgentStudio.Tasks.IParkedBlockerProbe>(sp =>
    new AgentStudio.Tasks.ParkedBlockerProbe(sp.GetService<AgentStudio.Git.GitService>(),
        sp.GetService<AgentStudio.Runner.AttemptAuthorityService>()));
builder.Services.AddSingleton<AgentStudio.Tasks.ParkedCardRecallSweep>();
builder.Services.AddSingleton<IAiOperatorEffect>(sp =>
    sp.GetRequiredService<AgentStudio.Tasks.ParkedCardRecallSweep>());
builder.Services.AddHostedService<AgentStudio.Tasks.ParkedCardRecallSweepHostedService>();
// AGT-2818: the pickup lanes get the same treatment the parked lane got. A card
// the pickup gate skips is held, not queued, and the sweep names the existing
// backlog of silently held cards once at boot. Report-only as well: it never
// releases a gate and never drops an edge.
builder.Services.AddSingleton<AgentStudio.Tasks.PickupHoldSweep>();
// Hosted wiki publication (AGT-2278): the deployment checkout advances to the
// accepted documentation revision through a supervised fetch + atomic
// promotion instead of a manual file copy. Registered BEFORE ProjectDocsService
// so the docs surface resolves reads against the published commit.
builder.Services.AddSingleton<WikiPublicationService>();
builder.Services.AddSingleton<ProjectDocsService>();
builder.Services.AddSingleton<WikiContentCache>();
// Warms the central wiki cache off the startup path and logs the periodic
// hit/miss/fill rollup. See WikiCacheWarmupService for why this must not block
// StartAsync.
builder.Services.AddHostedService<WikiCacheWarmupService>();
// Scheduled publication trigger. Off unless WikiPublication:Enabled is set, so
// a local dev seat and the stable supervisor seat never fetch for the wiki.
builder.Services.AddHostedService<WikiPublicationSyncService>();
// Lexical wiki search (BM25 in-memory index, lazily rebuilt on a docs
// fingerprint change) with the fail-open semantic query-expansion layer.
builder.Services.AddSingleton<WikiSearchService>();
builder.Services.AddSingleton<ProjectStyleGuideService>();
builder.Services.AddSingleton<PromptEnrichmentService>();
builder.Services.AddSingleton<CardWritingGuide>();
builder.Services.AddSingleton<ManagedRepositoryMutationService>();
builder.Services.AddSingleton<WorkbenchCatalogueService>();
builder.Services.AddSingleton<DossierCardsService>();
builder.Services.AddSingleton<DossierItemReferenceService>();
builder.Services.AddSingleton<DossierMaintenanceService>();
builder.Services.AddSingleton<WorkbenchChangeNotifier>();
builder.Services.AddSingleton<IWorkbenchSpawnedCardCleanup, WorkbenchSpawnedCardCleanup>();
builder.Services.AddSingleton<WorkbenchDecisionService>();
builder.Services.AddSingleton<WorkbenchRevisionRoundService>();
builder.Services.AddSingleton<WorkbenchPromotionService>();
builder.Services.AddSingleton<WorkbenchReviewService>();
// AGT-2803: the classification vocabulary. The areas registry merges the
// product defaults with the project additions from the workspace project
// settings; the glossary service owns the area's wiki page; the Dossier tag
// writer is the descriptor's tags[] boundary.
builder.Services.AddSingleton<AgentStudio.Areas.AreaRegistryService>();
builder.Services.AddSingleton<AgentStudio.Areas.AreaGlossaryService>();
builder.Services.AddSingleton<WorkbenchTagService>();
builder.Services.AddSingleton<WorkbenchLifecycleService>();
builder.Services.AddSingleton<AgentStudio.Proposals.ProjectProposalService>();
builder.Services.AddSingleton<AgentStudio.Proposals.ProjectProposalDraftingService>();
// Wiki-grading maintenance run (AGT-2051): the maintenance-model default (its own
// config class in the CLI-management area), the companion sidecar writer, the
// grader seam (production = the one-shot CLI rail), and the run orchestrator.
builder.Services.AddSingleton<AgentStudio.Docs.WikiMaintenanceModelService>();
builder.Services.AddSingleton<AgentStudio.Docs.WikiAgentReadStore>();
builder.Services.AddSingleton<AgentStudio.Docs.WikiCompanionStore>();
builder.Services.AddSingleton<AgentStudio.Docs.WikiAgentReadService>();
builder.Services.AddSingleton<AgentStudio.Docs.IWikiPageGrader, AgentStudio.Docs.CliWikiPageGrader>();
builder.Services.AddSingleton<AgentStudio.Docs.WikiGradingService>();
builder.Services.AddSingleton<ProjectSteeringDocsService>();
builder.Services.AddSingleton<AgentDocsReadAnalyticsService>();
builder.Services.AddSingleton<SkillReadinessService>();
builder.Services.AddSingleton<ConceptDocsService>();
builder.Services.AddSingleton<SecurityReviewService>();
builder.Services.AddSingleton<AgentStudio.Design.DesignEvidenceService>();
// Quota probes: each CLI gets its own probe instance, all surfaced through QuotaService.
builder.Services.AddSingleton<IQuotaProbe, ClaudeQuotaProbe>();
builder.Services.AddSingleton<IQuotaProbe, CodexQuotaProbe>();
builder.Services.AddSingleton<IQuotaProbe, AntigravityQuotaProbe>();
builder.Services.AddSingleton<QuotaCacheStore>();
builder.Services.AddSingleton<QuotaHistoryStore>();
builder.Services.AddSingleton<ModelSelectionLedger>();
builder.Services.AddSingleton<CliVersionTracker>();
builder.Services.AddSingleton<NpmGlobalInstaller>();
builder.Services.AddSingleton<LocalCliRepairService>();
builder.Services.AddSingleton<QuotaService>();
builder.Services.AddSingleton(new AgentStudio.TaskServer.Contracts.HostQuotaCoordinator(
    builder.Configuration.GetValue<int?>("Quota:TtlSeconds")
    ?? AgentStudio.TaskServer.Contracts.HostQuotaCoordinator.DefaultTtlSeconds));
builder.Services.AddHostedService<HostQuotaSyncService>();
// Device sign-in and Git setup sessions are volatile; the monolith audits only the code-free outcome.
builder.Services.AddSingleton(services =>
{
    var audit = services.GetRequiredService<ILoggerFactory>().CreateLogger("AgentStudio.HostSetup.DeviceLogin");
    return new AgentStudio.TaskServer.Contracts.DeviceLoginSessions(services.GetRequiredService<TimeProvider>(),
        (request, actor, _) =>
        {
            audit.LogInformation("Device sign-in {Result}: host {HostId}, provider {Provider}, actor {Actor}",
                request.Status, request.HostId, request.Provider, actor);
            return Task.CompletedTask;
        });
});
builder.Services.AddSingleton<AgentStudio.TaskServer.Contracts.RunnerGitSetupStore>();
if (!builder.Environment.IsEnvironment("Test") && !underTestHost)
    builder.Services.AddHostedService<CliVersionMonitorHostedService>();
builder.Services.AddSingleton<CliQuotaCapsService>();
builder.Services.AddSingleton<CliQuotaWaitPolicyService>();
builder.Services.AddSingleton<CliFallbackPreferenceService>();
builder.Services.AddSingleton<ModelSelectionEffectiveService>();
builder.Services.AddSingleton<AgentStudio.Cli.IModelEquivalenceCatalog, AgentStudio.Cli.ModelEquivalenceCatalog>();
builder.Services.AddSingleton<CliQuotaFallbackService>();
builder.Services.AddSingleton<ModelSelectionPolicyStore>();
// MS-5: one selection service decides CLI, model and thinking level for every
// launch path; QuotaAdmissionService is its legacy adapter until MS-6.
builder.Services.AddSingleton<AgentStudio.Cli.IModelSelectionLedger>(sp =>
    new AgentStudio.Cli.LoggingModelSelectionLedger(
        sp.GetRequiredService<ILogger<AgentStudio.Cli.LoggingModelSelectionLedger>>(),
        sp.GetRequiredService<IConfiguration>(),
        ledger: sp.GetRequiredService<AgentStudio.Cli.ModelSelectionLedger>()));
builder.Services.AddSingleton<AgentStudio.Cli.ProviderRoutingHealth>();
builder.Services.AddSingleton<AgentStudio.Cli.ModelRoutingDrill>();
builder.Services.AddSingleton<AgentStudio.Cli.ModelSelectionService>();
builder.Services.AddSingleton<AgentStudio.Cli.IModelSelectionService>(sp =>
    sp.GetRequiredService<AgentStudio.Cli.ModelSelectionService>());
builder.Services.AddSingleton(sp =>
    new AgentStudio.Cli.QuotaAdmissionService(sp.GetRequiredService<AgentStudio.Cli.IModelSelectionService>()));
builder.Services.AddSingleton<AgentStudio.Cli.QuotaAdmissionRecorder>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TaskWatcherService>());
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService(sp => sp.GetRequiredService<TaskRunnerService>());
// F22: server-rendered conversation projection. The projector serves the
// GET /api/tasks/{id}/conversation endpoint and (when the feature flag is
// on) broadcasts deltas over TaskHub. Sources are registered so the
// IEnumerable<IConversationEventSource> ctor gets a deterministic order.
builder.Services.AddSingleton<IMarkdownRenderer, MarkdigRenderer>();
var projectionCacheSize = int.TryParse(builder.Configuration["ConversationProjection:CacheSize"], out var pcs) ? pcs : 50;
builder.Services.AddSingleton(new ConversationCache(projectionCacheSize));
builder.Services.AddSingleton<IConversationEventSource, CliOutputSource>();
builder.Services.AddSingleton<IConversationEventSource, OrchestratorSource>();
builder.Services.AddSingleton<IConversationEventSource, AutoReviewSource>();
builder.Services.AddSingleton<IConversationEventSource, RunnerEventSource>();
builder.Services.AddSingleton<IConversationEventSource, SystemEventSource>();
builder.Services.AddSingleton<ConversationProjector>();
builder.Services.AddSingleton<SourceWatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SourceWatcher>());
// Companion app sync (ADR-0018). Default-off; the HostedService loop exits
// immediately when Companion:Enabled is false. Bound from appsettings*.json.
builder.Services.Configure<CompanionSyncOptions>(builder.Configuration.GetSection(CompanionSyncOptions.SectionName));
builder.Services.AddSingleton<CompanionCommandDispatcher>();
builder.Services.AddHttpClient("companion-relay");
if (!publicDemoExecutionProfile)
    builder.Services.AddHostedService<CompanionSyncService>();
// Serialise enums as camelCase strings so the frontend can use string-literal
// unions (e.g. TaskSummaryStatus = 'none' | 'generating' | 'ready' | 'failed')
// instead of numeric values.
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(
        new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase));
});
// Public-demo request-rate ceiling (W34 §6 "Minimum mutation surface" /
// "Transport and browser boundary"). The partition function hands back an
// unlimited partition for local/networked; only the public-demo profile runs
// the middleware at all (see UseRateLimiter below).
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (rejected, token) =>
    {
        rejected.HttpContext.Response.ContentType = "application/json";
        rejected.HttpContext.Response.Headers.CacheControl = "no-store";
        await rejected.HttpContext.Response.WriteAsJsonAsync(new
        {
            error = "public-demo-rate-limited",
            message = "Too many requests. Slow down and try again shortly.",
        }, token);
    };

    var publicDemoRateLimited = SecurityProfiles.IsPublicDemo(builder.Configuration);
    var permitLimit = builder.Configuration.GetValue("Security:PublicDemoEdge:RateLimit:PermitLimit", 120);
    var windowSeconds = builder.Configuration.GetValue("Security:PublicDemoEdge:RateLimit:WindowSeconds", 60);
    options.GlobalLimiter = System.Threading.RateLimiting.PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        if (!publicDemoRateLimited)
            return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("unrestricted");
        var partitionKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = TimeSpan.FromSeconds(windowSeconds),
                QueueLimit = 0,
            });
    });
});
builder.Services.AddSignalR();
// Bridges TaskChangeNotifier + TaskTransitionService move events onto TaskHub
// (jobCreated / jobUpdated / jobMoved / jobDeleted / jobsReordered /
// jobsBulkChanged). Resolved + move-source-attached during startup wiring
// below so the notifier subscriptions are live before the first mutation.
builder.Services.AddSingleton<AgentStudio.Host.TaskHubBroadcaster>();
builder.Services.AddSingleton<AgentStudio.Host.WorkbenchHubBroadcaster>();
builder.Services.AddSingleton<AgentStudio.Host.GitStateHubBroadcaster>();
if (SecurityProfiles.IsLocal(builder.Configuration))
{
    builder.Services.AddCors(options =>
    {
        options.AddDefaultPolicy(policy =>
            policy.WithOrigins("http://localhost:4010", "http://localhost:4200")
                  .AllowAnyMethod()
                  .AllowAnyHeader()
                  .AllowCredentials());
    });
}

if (connectorProfile)
    builder.ConfigureConnectorProfile();

// WebApplicationFactory runs this entry point inside xUnit. Product workers
// are opt-in there: a test can add the hosted service it covers through
// ConfigureTestServices, or request the complete startup path explicitly.
// Outside xUnit the production registration set is untouched.
if (underTestHost && !builder.Configuration.GetValue("Startup:HostedServices", false))
    builder.Services.RemoveAll<IHostedService>();

startupPhases.Checkpoint("entryToBuild");
// Short-lived test hosts must not leave HttpClientFactory handler-expiry timers
// behind after their service providers have been disposed.
if (builder.Environment.IsEnvironment("Test"))
    builder.Services.ConfigureAll<Microsoft.Extensions.Http.HttpClientFactoryOptions>(options =>
        options.HandlerLifetime = Timeout.InfiniteTimeSpan);

// Fail before accepting work if the installed mandatory rule catalogue is incomplete.
_ = PromptRuleCatalogue.Default;
var app = builder.Build();
// Test-host overrides and deployment configuration are final only after Build().
// Reject a mistyped public-edge setting before the host accepts requests.
_ = SecurityProfiles.PublicCloudflareEdgeEnabled(app.Configuration);
startupPhases.Checkpoint("build");
hostTimeline.Attach(app.Services);
startupPhases.Attach(app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AgentStudio.StartupPhases"));
// Capture the secrets key-encryption key now, before any hosted service starts
// a child process: the source removes the variable from the process
// environment so CLI runs, build gates and project processes never inherit it.
app.Services.GetRequiredService<IKeyEncryptionKeySource>();

if (connectorProfile)
{
    await app.RunConnectorProfileAsync();
    return;
}

// Under a test host, WebApplicationFactory<Program> boots this entry point once
// per fixture and disposes the host at the end of each. Detach the process-
// global crash handlers on stop so reboots don't accumulate a growing chain of
// subscribers pinned to already-deleted temp log directories - that leak is what
// put dozens of finalizer-thread callbacks onto dead paths (the "[BackendFileLogger]
// WriteRaw failed: ... path not found" spam) and turned the crash-surface test's
// GC.WaitForPendingFinalizers() into a host-crash risk. Production keeps them for
// the whole process lifetime (the host stops only at real shutdown), so the
// ProcessExit shutdown marker still gets written there.
if (underTestHost)
{
    app.Lifetime.ApplicationStopped.Register(() =>
    {
        TaskScheduler.UnobservedTaskException -= onUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException -= onUnhandledException;
        AppDomain.CurrentDomain.ProcessExit -= onProcessExit;
    });
}

var networkedSecurityProfile = SecurityProfiles.IsNetworked(app.Configuration);
// Load the access state now, so a pending IAM migration (for example the
// operator token rebinding of OP-1) and its audit entries run at start
// rather than on the first request. An unreadable state does not stop the
// host: the load retries on every request, and the exception handler answers
// each of them with a 500 until the file is repaired.
if (networkedSecurityProfile)
{
    try { _ = app.Services.GetRequiredService<AccessSecurityStore>().BootstrapRequired; }
    catch (InvalidOperationException exception)
    {
        app.Services.GetRequiredService<ILogger<Program>>().LogError(exception,
            "The access state could not be loaded at start; a pending IAM migration runs on the first request that reads it.");
    }
}
var projectScopedSignalRProfile = networkedSecurityProfile || publicDemoExecutionProfile;
var includeExceptionDetails = SecurityProfiles.IsLocal(app.Configuration)
    && app.Configuration.GetValue<bool>("ErrorHandling:IncludeExceptionDetails");

// Loopback trust (first-owner bootstrap) is decided on the connection peer,
// which forwarding replaces below (AGT-3230).
app.UseConnectionPeerCapture();
app.UseOperatorListener();
// AGT-3954: note that a proxy forwarded the request before the headers are consumed;
// the structure view reads it as the observation of the edge.
var structureSelf = app.Services.GetRequiredService<AgentStudio.Management.StudioSelfObserver>();
app.Use(async (context, next) =>
{
    structureSelf.ObserveRequest(context.Request.Headers);
    try { await next(context); }
    finally { structureSelf.FinishRequest(); }
});
app.UseForwardedHeaders();
// Directly after forwarding, so every later short-circuit (Task Server proxy
// 404, rejections, exception handler) carries the framing and content policy
// too (AGT-3230).
if (networkedSecurityProfile) app.UseStudioResponseHeaders();
// Before routing, so the versioned core-attach paths Angular calls reach the
// same legacy handlers, guards, and security checks as before (AGT-2983).
app.UseStudioV1LegacyRouteAlias(TaskServerPlaneProxy.IsConfigured(app.Configuration));
app.UseRouting();
// Count each request by its route template and caller class (AGT-4739). The
// template comes from the endpoint routing selected; the caller class is read
// after the access middleware below has run.
app.UseMiddleware<AgentStudio.Diagnostics.RouteUsageMiddleware>();
// Every matched GET runs in a Git read scope keyed by its route template, so
// a read that starts Git outside the frozen S1 exceptions is counted, warned
// and, in strict mode, rejected (AGT-3321).
app.UseGitReadRequestGuard(app.Configuration);
// A tab running the previous frontend sees this on its next API response.
// The value is captured once from the installed artifacts, never from a
// checkout that might advance while this process is still running.
var publishedArtifactSha = app.Services.GetRequiredService<PublishedArtifactSha>().Value;
app.Use(async (context, next) =>
{
    if (servingGeneration is { } generation)
        context.Response.Headers[ServingGeneration.Header] =
            generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
    if (publishedArtifactSha is not null && context.Request.Path.StartsWithSegments("/api"))
        context.Response.OnStarting(() =>
        {
            if ((!networkedSecurityProfile && !publicDemoExecutionProfile)
                || context.Items.ContainsKey(AgentStudio.Security.AccessSecurityMiddleware.HumanPrincipalItem)
                || context.Items.ContainsKey(AgentStudio.Security.AccessSecurityMiddleware.RunnerPrincipalItem)
                || context.Items.ContainsKey(AgentStudio.Security.AccessSecurityMiddleware.ServiceAccountPrincipalItem))
                context.Response.Headers["X-Agent-Studio-Commit"] = publishedArtifactSha;
            return Task.CompletedTask;
        });
    await next(context);
});
// An explicitly selected standalone Task Server owns task data. Legacy task
// handlers still use TaskRepository; keep them closed. Studio's receipt reads,
// runner decision-job routes and the rule routes (which answer a typed 409)
// stay on the Studio receipt plane. Model routing is also Studio-owned.
// Case, journal and review capability routes use their own permission checks
// before calling the standalone authority. Magazine reads stay on Studio.
// The operator-intent POST moves cards
// through TaskRepository and stays closed.
if (TaskServerPlaneProxy.IsConfigured(app.Configuration))
{
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path;
        var segments = path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var studioDecisionPath = (HttpMethods.IsGet(context.Request.Method)
                && path.StartsWithSegments("/api/orchestration/decision-receipts"))
            || path.StartsWithSegments("/api/runner/orchestrator-decisions")
            || path.StartsWithSegments("/api/runner/personas")
            || segments is ["api", "workspaces", _, "decision-rules", ..];
        var endpoint = context.GetEndpoint();
        if (context.Request.Path.StartsWithSegments("/api")
            && !context.Request.Path.StartsWithSegments("/api/v1")
            && !studioDecisionPath
            && endpoint?.Metadata.GetMetadata<AgentStudio.Operator.OperatorCaseRoute>() is null
            && endpoint?.Metadata.GetMetadata<AgentStudio.Operator.OperatorJournalRoute>() is null
            && endpoint?.Metadata.GetMetadata<AgentStudio.Magazine.MagazineReadRoute>() is null
            && endpoint?.Metadata.GetMetadata<AgentStudio.Operator.OperatorAdmissionRoute>() is null
            && endpoint?.Metadata.GetMetadata<AgentStudio.Operator.StandaloneDecisionDeskReadRoute>() is null
            && endpoint?.Metadata.GetMetadata<AgentStudio.Cli.ModelSelectionServiceEndpoint>() is null
            && endpoint?.Metadata.GetMetadata<AgentStudio.Runner.StandaloneReviewRoute>() is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { code = "route-not-on-task-server" });
            return;
        }
        await next(context);
    });
}
if (networkedSecurityProfile || publicDemoExecutionProfile) app.UseHsts();
// Only the public-demo profile limits anything, so only it runs the rate
// limiter. RateLimitingMiddleware starts two partitioned limiters, each with a
// 100 ms heartbeat timer that nothing disposes. Under WebApplicationFactory
// those timers kept every stopped host reachable (about 2 timers and one host
// graph per boot; AGT-3107). The global limiter is disposed once the host has
// stopped serving; the middleware's internal endpoint limiter cannot be, so
// profiles without a limit do not create it.
if (SecurityProfiles.IsPublicDemo(app.Configuration))
{
    app.UseRateLimiter();
    var rateLimiterOptions = app.Services
        .GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.RateLimiting.RateLimiterOptions>>();
    app.Lifetime.ApplicationStopped.Register(() => rateLimiterOptions.Value.GlobalLimiter?.Dispose());
}
app.UsePublicDemoExecutionLock();
// Runs after the execution lock: a route S2 already denies by identity keeps
// its specific execution-disabled code, and this is the broader net behind
// it (blanket unsafe-method + explicit read-allowlist denial, TLS, headers,
// viewer session). See PublicDemoEdgeMiddleware.
app.UsePublicDemoReadOnlyEdge();

app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        var feature = context.Features.Get<IExceptionHandlerPathFeature>();
        var exception = feature?.Error;

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";

        var response = new Dictionary<string, object?>
        {
            ["error"] = includeExceptionDetails
                ? exception?.Message ?? "An unexpected server error occurred."
                : "An unexpected server error occurred.",
            ["path"] = feature?.Path,
            ["traceId"] = context.TraceIdentifier,
            ["timestamp"] = DateTimeOffset.UtcNow
        };

        if (includeExceptionDetails)
        {
            response["exceptionType"] = exception?.GetType().FullName;
            response["stackTrace"] = exception?.StackTrace;
            response["exception"] = exception?.ToString();
        }

        await context.Response.WriteAsJsonAsync(response);
    });
});

if (SecurityProfiles.IsLocal(app.Configuration)) app.UseCors();

// In the networked profile this is the authentication and authorization
// boundary. X-Client-Id remains attribution only and is never consulted as a
// credential. Local development retains the legacy attribution middleware.
app.UseOperatorListener();
app.UseAccessSecurity();
app.UseMiddleware<AgentStudio.Diagnostics.ArtifactRequestLimitMiddleware>();

// The local profile's X-Client-Id registration boundary rejects mutations from
// unregistered identities and stamps lastSeenAt on known ones. This is local
// attribution only, never authentication. Carve-outs for client registration,
// hubs, and health checks live in the middleware itself.
if (!networkedSecurityProfile) app.UseClientIdentity();

// Management intent is authoritative for admission. Reads, recovery controls,
// and the bounded set of writes needed to drain an existing Runner remain live.
app.UseManagementMode();
startupPhases.Checkpoint("middleware");

// Touch the identity store at boot so the bootstrap "local-default" identity
// is created before any caller looks at it.
startupPhases.Run("ClientIdentityStore.EnsureLoaded",
    () => app.Services.GetRequiredService<ClientIdentityStore>().EnsureLoaded());

// Ensure state folders exist and migrate legacy flat jobs
startupPhases.Run("TaskStateMachine.EnsureStateFoldersAndMigrate",
    () => app.Services.GetRequiredService<TaskStateMachine>().EnsureStateFoldersAndMigrate());
// Clear abandoned integration-slot index locks before boot recovery invokes git.
if (!publicDemoExecutionProfile) try
{
    startupPhases.Run("IntegrationWorktreeStartupLockSweep",
        () => app.Services.GetRequiredService<AgentStudio.Git.IntegrationWorktreeStartupLockSweep>().RunOnce());
}
catch (Exception ex)
{
    crashRecorder.Record("IntegrationWorktreeStartupLockSweep", ex);
}

// AGT-3567: the one-time repair, backfill and report sweeps below are
// idempotent and change nothing on a workspace they already ran on, but the
// first of them builds the task index that TaskAccess boot then rebuilds. A
// Test hosts skip them by default and can request the production sweep path
// with Startup:RepairSweeps=true. Recovery (crash recovery, the stale-progress
// archiver, run adoption unless Runner:RunLiveness:Enabled is false) still
// runs. Outside test hosts and Test environments the setting is ignored.
var runRepairSweeps = !(underTestHost || app.Environment.IsEnvironment("Test") || app.Environment.IsEnvironment("Testing"))
    || app.Configuration.GetValue("Startup:RepairSweeps", !underTestHost);

// Backfill jobs that carry agent:"human" + cliType:null + model:null with owner
// client defaults. Idempotent; no-op once all jobs are already migrated.
if (runRepairSweeps)
{
    var backfillCount = startupPhases.Run("BackfillAgentDefaults",
        () => app.Services.GetRequiredService<TaskMutationService>().BackfillAgentDefaults());
    if (backfillCount > 0)
        app.Services.GetRequiredService<ILogger<Program>>()
            .LogInformation("Backfilled agent defaults on {Count} job(s)", backfillCount);
}

// F45a: populate a missing project registry from configured WatchPaths.
// An existing registry is authoritative, and an invalid file aborts startup.
// The pass does not move or rename watched project data.
try
{
    startupPhases.Run("RegistryBootstrap", () => AgentStudio.Registry.RegistryBootstrap.Run(
        app.Services.GetRequiredService<AgentStudio.Registry.WorkspaceRegistry>(),
        app.Services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>(),
        app.Services.GetRequiredService<TaskScannerService>(),
        app.Services.GetRequiredService<ILogger<Program>>()));
}
catch (ProjectRegistryLoadException ex)
{
    crashRecorder.Record("RegistryBootstrap", ex);
    throw;
}
catch (Exception ex)
{
    crashRecorder.Record("RegistryBootstrap", ex);
}

// Backfill task keys (ATP-NNN) on jobs created before key generation was wired
// into CreateJob. Runs after RegistryBootstrap so project short codes exist.
// Idempotent; no-op once all jobs carry a key.
if (runRepairSweeps)
{
    var mutations = app.Services.GetRequiredService<TaskMutationService>();
    var keyCount = startupPhases.Run("BackfillTaskKeys", mutations.BackfillTaskKeys);
    if (keyCount > 0)
        app.Services.GetRequiredService<ILogger<Program>>()
            .LogInformation("Backfilled task keys on {Count} job(s)", keyCount);

    // Resolve any duplicate display keys (two tasks sharing one key). The
    // sweep is idempotent and a no-op once every key is unique; it keeps the
    // oldest task on the contested key and re-keys the namesakes. Runs after
    // the backfill so freshly stamped jobs are part of the uniqueness check.
    var dedupCount = startupPhases.Run("DeduplicateTaskKeys", mutations.DeduplicateTaskKeys);
    if (dedupCount > 0)
        app.Services.GetRequiredService<ILogger<Program>>()
            .LogWarning("Resolved duplicate task keys by re-keying {Count} task(s)", dedupCount);

    startupPhases.Run("WarnDuplicateIds", () => TaskProjectionCards.WarnDuplicateIds(
        app.Services.GetRequiredService<TaskScannerService>().ScanAllJobsWithArchive(),
        app.Services.GetRequiredService<ILogger<Program>>()));
}

// ReviewAttempts are claimable only while their owning task remains in Auto
// Review. Repair stale authority left behind by older terminal lane moves
// before any Remote Review Executor can poll this process.
if (runRepairSweeps) try
{
    var repaired = startupPhases.Run("ReviewAttemptTaskLifecycle.BootSweep",
        () => app.Services.GetRequiredService<ReviewAttemptTaskLifecycleService>().SweepUnclaimableAttempts());
    if (repaired > 0)
    {
        app.Services.GetRequiredService<ILogger<Program>>()
            .LogWarning(
                "review-attempt-boot-sweep superseded={Superseded}",
                repaired);
    }
}
catch (Exception ex)
{
    crashRecorder.Record("ReviewAttemptTaskLifecycle.BootSweep", ex);
}

// One-time initialization of durable per-page agent read counters from the
// historical cli-output.log inventory. The marker makes subsequent boots a
// cheap no-op; this runs before CLI reattachment and before the listener starts
// so historical and new live observations cannot race each other.
if (runRepairSweeps) try
{
    startupPhases.Run("WikiAgentReadBackfill",
        () => app.Services.GetRequiredService<AgentStudio.Docs.WikiAgentReadService>().EnsureBackfilled());
}
catch (Exception ex)
{
    crashRecorder.Record("WikiAgentReadBackfill", ex);
}

// AGT-4239: the Git-backed commit and attribution repairs below are one-time,
// idempotent and marker-gated, but each one reads Git per card and, before the
// task index cache is bound, walked the whole task tree per card. On a 4,000-card
// workspace that kept the host unhealthy past the deploy window. They now run
// after the listener, in this order, on one dedicated thread once the first
// task index publication exists, and each keeps only integration and push
// admission closed until it ends (MergeIntoDevelopRunner logs the waiting
// reason). Hosts that do not run hosted services (plain test hosts) keep the
// synchronous order so their assertions still see the repaired state.
var startupRepairs = app.Services.GetRequiredService<AgentStudio.Pipeline.StartupRepairAdmission>();
var deferStartupRepairs = !underTestHost || app.Configuration.GetValue("Startup:HostedServices", false);
void StartupRepair(string name, Action repair)
{
    void Guarded()
    {
        try { repair(); }
        catch (Exception ex) { crashRecorder.Record(name, ex); throw; }
    }
    if (deferStartupRepairs)
    {
        startupRepairs.Enqueue(name,
            AgentStudio.Pipeline.StartupAdmission.Integration | AgentStudio.Pipeline.StartupAdmission.Push, Guarded);
        return;
    }
    try { startupPhases.Run(name, Guarded); }
    catch (Exception ex) { SilentCatch.Note(ex, "synchronous start-up repair failed; recorded by the crash recorder"); }
}

// One-time migration from the legacy [repository] commit-subject convention to
// the structured repository field used by multi-repository delivery status.
if (runRepairSweeps)
    StartupRepair("CommitRepositoryBackfill",
        () => app.Services.GetRequiredService<TaskMutationService>().BackfillLegacyCommitRepositories());

// One-time, idempotent repair of Git-derived commit file metadata on live
// cards. The sweep reads Git and writes only task.json through the owning
// mutation service; entries with complete metadata make later boots a no-op.
if (runRepairSweeps)
    StartupRepair("CommitMetadataBackfill",
        () => app.Services.GetRequiredService<TaskMutationService>().BackfillMissingCommitMetadata());

// One-time, conservative repair of historical rebase/steer generations. The
// persisted report is also the completion marker. Ambiguous file-breadth cases
// remain untouched and visible in that report.
if (runRepairSweeps)
    StartupRepair("SupersededCommitSweep",
        () => app.Services.GetRequiredService<SupersededCommitSweep>().RunOnce());

// AGT-2818: announce every card currently held in a pickup lane, so the backlog
// that accumulated while the state was invisible becomes visible once. Purely a
// report; nothing here changes what the pickup gate admits.
if (runRepairSweeps) try
{
    startupPhases.Run("PickupHoldSweep",
        () => app.Services.GetRequiredService<AgentStudio.Tasks.PickupHoldSweep>().RunOnce());
}
catch (Exception ex)
{
    crashRecorder.Record("PickupHoldSweep", ex);
}

// One-time repair for recent remote completions whose integration branch had
// already advanced to the result SHA and therefore collapsed commits[] to an
// empty merge-base range. The same pass materializes missing remote token
// receipts from the durable CLI log.
if (runRepairSweeps)
    StartupRepair("RemoteCompletionAttributionSweep",
        () => app.Services.GetRequiredService<RemoteCompletionAttributionSweep>().RunOnce());

// AGT-3717: one-time re-attribution of deliveries whose own runner salvage
// commit named a related card in its subject, which the attribution guard
// rejected before it exempted that commit.
if (runRepairSweeps)
    StartupRepair("SalvageSubjectAttributionRepair",
        () => app.Services.GetRequiredService<RemoteCompletionAttributionSweep>().RunSalvageSubjectRepairOnce());

// Repair passing reviewed deliveries escalated after an integration merge
// imported another card's commit into their fenced result range.
if (runRepairSweeps)
    StartupRepair("IntegrationHistoryAttributionRepair",
        () => app.Services.GetRequiredService<RemoteCompletionAttributionSweep>().RunIntegrationHistoryRepairOnce());

// Repair passing reviewed deliveries escalated because the subject guard read a
// finding id or a key the card references as another card's work (AGT-3854).
if (runRepairSweeps)
    StartupRepair("CommitSubjectKeyAttributionRepair",
        () => app.Services.GetRequiredService<RemoteCompletionAttributionSweep>().RunCommitSubjectKeyRepairOnce());

// Cap legacy durable CLI logs after the one-time full-history wiki read
// backfill but before CLI reattachment can append new output. The sweep also
// ensures the sole rotation file stays outside workspace evidence commits.
// It is idempotent and cheap once every active/rotated file is bounded.
if (runRepairSweeps) try
{
    startupPhases.Run("CliOutputLogMaintenance",
        () => app.Services.GetRequiredService<CliOutputLogMaintenanceService>().Run());
}
catch (Exception ex)
{
    crashRecorder.Record("CliOutputLogMaintenance", ex);
}

// AGT-2438: one-time, idempotent repair for accepted legacy cards whose
// status.md is missing. The same TaskTransitionService owns the live invariant
// and this backfill, so both paths synthesize exactly the same honest Result
// scaffold. Repaired files carry an operator-backfill marker; later boots are
// no-ops because existing non-empty Result documents are never overwritten.
if (runRepairSweeps) try
{
    startupPhases.Run("ResultDocumentBackfill",
        () => app.Services.GetRequiredService<TaskTransitionService>().BackfillMissingResultDocuments());
}
catch (Exception ex)
{
    crashRecorder.Record("ResultDocumentBackfill", ex);
}

// Reconcile the historical remote-claim bug before runner pickup begins. The
// mutation service converts proven-delivered or terminal intents into timeline
// receipts and leaves genuinely newer queued follow-ups untouched.
if (runRepairSweeps) try
{
    startupPhases.Run("PendingIntentReconciliation",
        () => app.Services.GetRequiredService<TaskTransitionService>().ReconcilePendingIntents());
}
catch (Exception ex)
{
    crashRecorder.Record("PendingIntentReconciliation", ex);
}

// ADR-0020: run the crash-recovery sweep BEFORE the first runner tick. Any
// surviving completion-marker.json finishes its 3-progress -> 4-review move
// here, and any orphan working-tree changes are queued for operator
// confirmation before a crash-recovery commit is created. Sync wait is
// intentional: we want the runner to see the recovered state on its first scan.
//
// F21 boot order: CrashRecoveryService runs before StaleProgressArchiver
// because crash-recovery may complete a half-finished transition
// (3-progress -> 4-auto-review) that the archiver would otherwise mistake
// for a stuck orphan. The two services also share the per-project
// LaneMutexRegistry, so even an accidental reorder cannot produce a
// concurrent rename against the same slug - the sequential ordering is
// belt-and-braces.
// Run-Liveness Slice A boot adoption scan (Rule 4, "no zombie survives 60s"):
// every 3-progress card without a live run-heartbeat is acted on immediately.
// This is the authoritative, PHASE-AWARE handler for the after-restart zombie
// wave (belegt AGT-1811/1914/1941) and runs BEFORE CrashRecoveryService so the
// blanket stale-lock requeue never mis-handles the AGT-1932 case (run finished
// AND merged, only post-processing died): the adoption scan demotes an
// interrupted execution run to 2-ready (clearing the resume pointer to break the
// "No conversation found" launch-fail chain) but re-triggers post-processing for
// a finished run instead of re-running the completed agent. Sync wait is
// intentional: the runner must see the adopted state on its first scan.
if (!publicDemoExecutionProfile) try
{
    startupPhases.Run("RunLivenessMonitor.AdoptOnBoot",
        () => app.Services.GetRequiredService<RunLivenessMonitor>().AdoptOnBootAsync().GetAwaiter().GetResult());
}
catch (Exception ex)
{
    crashRecorder.Record("RunLivenessMonitor.AdoptOnBoot", ex);
}

if (!publicDemoExecutionProfile) try
{
    startupPhases.Run("CrashRecoveryService",
        () => app.Services.GetRequiredService<CrashRecoveryService>().RecoverAsync().GetAwaiter().GetResult());
}
catch (Exception ex)
{
    // Recovery never blocks boot; a failure here is logged and surfaced
    // through the crash recorder so the operator can find it.
    crashRecorder.Record("CrashRecoveryService", ex);
}

// After file-level crash recovery, sweep the 3-progress lane for folders that
// have been wedged past the resume window. Pairs with crash recovery: that
// rescues changes, this rescues the lane (one running job per project, ADR-0001).
if (!publicDemoExecutionProfile) try
{
    var archiver = app.Services.GetRequiredService<StaleProgressArchiver>();
    startupPhases.Run("StaleProgressArchiver.Sweep", () => archiver.SweepAsync().GetAwaiter().GetResult());
    // Failed-pickup-elimination (supersedes ADR-0028/0029): drain any folders
    // that linger in the retired 3a-failed-pickup lane from before this change
    // - real tasks back to 2-ready, debris to 7-archive - after the sweep so a
    // folder requeued from 3-progress is never also drained. Idempotent once
    // the lane is empty.
    startupPhases.Run("StaleProgressArchiver.DrainFailedPickupLane",
        () => archiver.DrainFailedPickupLaneAsync().GetAwaiter().GetResult());
}
catch (Exception ex)
{
    crashRecorder.Record("StaleProgressArchiver", ex);
}
startupPhases.Checkpoint("bootSweeps");

// Wire the aggregation cache onto the bus store. Every successful append
// updates the per-project tallies in O(1), so /token-aggregate requests
// do not scan messages. The cache backfills lazily on first use.
//
// SignalR push: also broadcast every appended message as `busMessageAdded`
// so the Observability panel can drop its polling loop. The push is
// fire-and-forget; subscribers reconnect their own snapshot if they fall
// behind.
try
{
    var store = app.Services.GetRequiredService<AgentMessageBusStore>();
    var cache = app.Services.GetRequiredService<BusAggregationCache>();
    var pushHub = app.Services.GetRequiredService<IHubContext<TaskHub>>();
    store.OnAppended = (workspace, msg) =>
    {
        try { cache.OnAppended(workspace, msg); } catch (Exception ex) { SilentCatch.Note(ex, "BusAggregationCache.OnAppended"); }
        if (msg.Kind == "token-usage" && !string.IsNullOrWhiteSpace(msg.JobId))
        {
            try { app.Services.GetRequiredService<AgentStudio.Tokens.TaskTokenUsageCache>().OnTokenUsageAppended(msg); }
            catch (Exception ex) { SilentCatch.Note(ex, "TaskTokenUsageCache.OnTokenUsageAppended"); }
        }
        try
        {
            var recipients = projectScopedSignalRProfile
                ? !string.IsNullOrWhiteSpace(msg.Project)
                    ? pushHub.Clients.Group(TaskHub.ProjectGroup(msg.Project, app.Services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>()))
                    : pushHub.Clients.Group(TaskHub.UnscopedSecurityGroup)
                : pushHub.Clients.All;
            _ = recipients.SendAsync("busMessageAdded", msg);
        }
        catch (Exception ex) { SilentCatch.Note(ex, "busMessageAdded SignalR push"); }
    };
}
catch (Exception ex) { crashRecorder.Record("BusAggregationCache.Wire", ex); }

// Wire up FileSystemWatcher → SignalR push
var watcher = app.Services.GetRequiredService<TaskWatcherService>();
var hubContext = app.Services.GetRequiredService<IHubContext<TaskHub>>();
watcher.OnJobChanged += _ => hubContext.Clients.All.SendAsync("jobsChanged");
var eventProjects = app.Services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>();
IClientProxy ProjectEventClients(string projectName)
    => projectScopedSignalRProfile
        ? hubContext.Clients.Group(TaskHub.ProjectGroup(projectName, eventProjects))
        : hubContext.Clients.All;
IClientProxy TaskEventClients(string jobId)
{
    if (!projectScopedSignalRProfile) return hubContext.Clients.All;
    var task = app.Services.GetRequiredService<TaskScannerService>().FindJob(jobId);
    return task is null
        ? hubContext.Clients.Group("project:unresolved")
        : ProjectEventClients(task.ProjectName);
}

// Fine-grained job-mutation push (jobCreated / jobUpdated / jobMoved /
// jobDeleted / jobsReordered / jobsBulkChanged). Resolving the singleton
// attaches its TaskChangeNotifier subscriptions; AttachMoveSource hooks the
// transition service's move event. See backend/Hubs/TaskHubBroadcaster.cs.
var jobHubBroadcaster = app.Services.GetRequiredService<AgentStudio.Host.TaskHubBroadcaster>();
jobHubBroadcaster.AttachMoveSource(app.Services.GetRequiredService<TaskTransitionService>());
// gitStateChanged push (AGT-2726): resolving the singleton attaches it to
// GitStateIndexService.RepositoryIndexed. See backend/Host/Hubs/GitStateHubBroadcaster.cs.
app.Services.GetRequiredService<AgentStudio.Host.GitStateHubBroadcaster>();
// structureDelta push (AGT-3954): resolving the singleton attaches it to
// StructureSnapshotService.DeltaPublished. See backend/Host/Hubs/StructureHubBroadcaster.cs.
app.Services.GetRequiredService<AgentStudio.Host.StructureHubBroadcaster>();

// Cycle 1: bind the in-memory snapshot cache. TaskScannerService.ScanAllJobs
// now serves from cache; TaskWatcherService.OnJobChanged invalidates it on
// external file changes, mutation services invalidate it on API writes.
// Without this two-line bridge the cache exists but nothing fills or
// invalidates it, and ScanAllJobs falls back to per-call disk walks.
var jobIndexCache = app.Services.GetRequiredService<TaskIndexCache>();
var jobStatsMetadataCache = app.Services.GetRequiredService<JobStatsMetadataCache>();
var taskScanner = app.Services.GetRequiredService<TaskScannerService>();
taskScanner.SetIndexCache(jobIndexCache);
taskScanner.SetStatsMetadataCache(jobStatsMetadataCache);
taskScanner.SetOrchestrationStore(app.Services.GetRequiredService<MonolithOrchestrationStore>());
watcher.OnJobChanged += path =>
{
    var taskJson = string.Equals(Path.GetFileName(path), "task.json", StringComparison.OrdinalIgnoreCase)
        ? path : Path.Combine(path, "task.json");
    if (!jobIndexCache.IsCurrentTaskJson(taskJson))
        jobIndexCache.Invalidate(TaskIndexCache.InvalidationSource.External,
            changedPath: path);
};
// AGT-3088: board reads serve the last published snapshot and refresh it in
// the background; once that refresh catches up with an invalidation a board
// read was served stale against, one debounced jobsBulkChanged tells every
// client to revalidate (a conditional read, so an unmoved board costs a 304).
jobIndexCache.AttachBulkChangedPublisher(app.Services.GetRequiredService<TaskChangeNotifier>().PublishBulkChanged);
watcher.OnPathChanged += jobIndexCache.NotifyCoreFileChanged;
watcher.OnJobChanged += _ => jobStatsMetadataCache.Invalidate();
// AGT-2703: the board ETag needs the events the line above filters out. The
// task index only cares about task.json semantics and folder structure, while
// the board response also projects generated sidecars, so the validator folds
// in a counter over the raw path stream.
app.Services.GetRequiredService<TaskSidecarGeneration>().Attach(watcher);
// AGT-4800: archived card folders are not watched. A card the API restores
// from the archive is watched again at once instead of at the next timed pass.
app.Services.GetRequiredService<TaskChangeNotifier>().TaskMoved += move =>
{
    if (string.Equals(move.FromState, TaskStates.Archive, StringComparison.Ordinal))
        _ = Task.Run(watcher.ReconcileArchivedCards);
};

// Central wiki read model: bind the process-wide cache and rebuild it eagerly
// on debounced docs/ watcher events. All wiki endpoints then read an
// already-published snapshot instead of validating it with a per-request
// filesystem walk. The binding has to happen here, before the host starts, so
// that WikiCacheWarmupService (registered above) fills the same instance the
// endpoints read. The warmup itself runs in the background - preloading a
// multi-hundred-file docs/ tree synchronously would delay the HTTP listener.
var wikiContentCache = app.Services.GetRequiredService<WikiContentCache>();
var projectDocs = app.Services.GetRequiredService<ProjectDocsService>();
projectDocs.SetWorkbenchCatalogue(app.Services.GetRequiredService<WorkbenchCatalogueService>());
projectDocs.SetWikiContentCache(wikiContentCache);
// Publication refreshes the same cache after it promotes a revision, so the
// first reader after a promotion is warm on the new commit. The binding is
// deferred for the same reason as the one above: the cache is built over
// ProjectDocsService, which reads the published revision back from this service.
app.Services.GetRequiredService<WikiPublicationService>().SetWikiContentCache(wikiContentCache);
watcher.OnWikiChanged += (projectName, _) =>
    wikiContentCache.Invalidate(projectName, WikiContentCache.InvalidationSource.Watcher);
// Dossier events follow the synchronous cache refresh, so a client reload
// after the event reads the new catalogue. Initial hub snapshots load in the
// background because catalogue discovery may wait for the first task scan.
var workbenchHubBroadcaster = app.Services.GetRequiredService<AgentStudio.Host.WorkbenchHubBroadcaster>();
workbenchHubBroadcaster.Attach(
    watcher,
    app.Services.GetRequiredService<WorkbenchChangeNotifier>());

// TaskAccess layer (ADR-0024): the first index publication starts at boot so
// boot-time disk problems surface early. With a persisted board (Git facts
// S5) it runs in the background and board reads answer restored; on a first
// start it is a synchronous read before the listener, as before. The host's
// other lifecycle calls (ReloadProjectAsync, ShutdownAsync) are wired through
// the typed interface and used by callers, not at startup.
_ = startupPhases.Run("TaskAccessHost.Boot", () => app.Services.GetRequiredService<AgentStudio.TaskAccess.ITaskAccessHost>()
    .BootAsync());
workbenchHubBroadcaster.InitializeSnapshotsAfterBoot(jobIndexCache);

// Pre-warm AgentMessageBusStore projections for every watched project
// BEFORE the HTTP listener starts. The grouped-jobs endpoint folds in
// per-project token totals (BuildTokenLookup -> SummarizePerJob ->
// BusTokenEntryConverter.LoadOrchestratorEntries -> Store.Query ->
// GetOrLoad), so a cold projection forces the first /api/tasks/grouped
// caller to wait for tens of seconds while a multi-megabyte JSONL tree
// is parsed. On real workspaces (Runbook ~ 100MB / >100k lines) that
// lazy-load wedges the post-restart UpdateVerifier window — the verifier
// sees /healthz=200 but /api/tasks/grouped never drains. Paying the
// parse cost here moves the cost out of the first request. Per-project
// warmups run in parallel so total boot time is bounded by the slowest
// project rather than the sum.
{
    var warmupSw = System.Diagnostics.Stopwatch.StartNew();
    var workspaceRoot = app.Configuration["TaskRepository"];
    var scannerForWarmup = app.Services.GetRequiredService<TaskScannerService>();
    var busStore = app.Services.GetRequiredService<AgentMessageBusStore>();
    var warmupLogger = app.Services.GetRequiredService<ILogger<Program>>();
    if (string.IsNullOrWhiteSpace(workspaceRoot))
    {
        warmupLogger.LogInformation("bus-warmup-skipped reason=TaskRepository-unset");
    }
    else
    {
        var projects = scannerForWarmup.GetWatchPaths()
            .Select(e => e.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var counts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var failures = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        try
        {
            startupPhases.Run("BusProjectionWarmup", () => Parallel.ForEach(projects, project =>
            {
                try
                {
                    var n = busStore.WarmProject(workspaceRoot!, project);
                    counts[project] = n;
                }
                catch (Exception ex)
                {
                    failures[project] = ex.GetType().Name + ": " + ex.Message;
                }
            }));
        }
        catch (Exception ex)
        {
            crashRecorder.Record("BusProjectionWarmup", ex);
        }
        warmupSw.Stop();
        var totalMessages = counts.Values.Sum();
        warmupLogger.LogInformation(
            "bus-warmup-complete projects={ProjectCount} messages={MessageCount} failures={FailureCount} elapsedMs={ElapsedMs}",
            counts.Count, totalMessages, failures.Count, warmupSw.ElapsedMilliseconds);
        foreach (var kv in failures)
        {
            warmupLogger.LogWarning("bus-warmup-failure project={Project} error={Error}", kv.Key, kv.Value);
        }
    }
}

// Warm the local Codex catalogue for local execution diagnostics. The standard
// route and the execution-host catalogue are independent of this probe.
if (!app.Environment.IsEnvironment("Test")
    && !app.Environment.IsEnvironment("Testing")
    && !publicDemoExecutionProfile
    && app.Configuration.GetValue("CodexModels:WarmupOnBoot", true))
{
    _ = Task.Run(async () =>
    {
        var codexWarmupLogger = app.Services.GetRequiredService<ILogger<Program>>();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var router = app.Services.GetRequiredService<CliRouter>();
            var catalog = await router.Get(CliTypes.Codex).GetModelCatalogAsync(false, cts.Token);
            codexWarmupLogger.LogInformation(
                "codex-model-warmup-complete models={ModelCount} detectedDefault={DetectedDefault} source={Source}",
                catalog.Models?.Count ?? 0,
                ModelMetadataRegistry.DetectedCodexDefault ?? "<none>",
                catalog.Source);
        }
        catch (Exception ex)
        {
            codexWarmupLogger.LogInformation(
                "codex-model-warmup-skipped reason={Reason}", ex.GetType().Name + ": " + ex.Message);
        }
    });
}

// Wire TaskTransitionService move events to atomically clear the per-project
// runner's _activeJobId when the active job is moved out of 3-progress.
// Without this, an external move (API or otherwise) leaves the runner pinned
// to a slug whose folder has left the lane, every pickup tick short-circuits
// on `active != null`, and the project wedges until backend restart.
var transitionsForRunner = app.Services.GetRequiredService<TaskTransitionService>();
var runnerForTransitions = app.Services.GetRequiredService<TaskRunnerService>();
transitionsForRunner.OnJobMoved += (projectName, jobId, fromState, toState) =>
{
    if (fromState != TaskStates.Progress) return;
    runnerForTransitions.ClearActiveJobForProject(
        projectName, jobId,
        $"job moved out of 3-progress externally ({fromState} -> {toState})");
};

// PUB-2 automation ladder. Package targets are clamped to suggest; only the
// website auto rung subscribes to acceptance and waits for the asynchronous
// integration merge before dispatching the existing deploy workflow.
// OP-2: a lane move starts the next decision sweep at once, so an escalation
// or a human review reaches the stream before the sweep interval ends.
var operatorDecisionsForTransitions = app.Services.GetRequiredService<OperatorDecisionPublisher>();
transitionsForRunner.OnJobMoved += (_, _, _, _) => operatorDecisionsForTransitions.Wake();

var publishActionsForTransitions = app.Services.GetRequiredService<PublishActionService>();
transitionsForRunner.OnJobMoved += (projectName, jobId, _, toState) =>
{
    if (toState == TaskStates.Completed)
        publishActionsForTransitions.HandleTaskAccepted(projectName, jobId);
};

// Defensive: when a non-API task change touches the watch tree, reconcile only
// the affected project's active runner against its captured task folder. This
// deliberately avoids a global FindJob/index scan on the watcher callback.
watcher.OnJobChanged += path => runnerForTransitions.ReconcileRunnerForPath(path);

// Wire up CLI events → SignalR push (across all CLI backends via the router)
var cliRouter = app.Services.GetRequiredService<CliRouter>();
var wikiAgentReads = app.Services.GetRequiredService<AgentStudio.Docs.WikiAgentReadService>();
cliRouter.OnOutput += (cliType, jobId, line) =>
{
    try { wikiAgentReads.ProcessOutput(jobId, new[] { line }); }
    catch (Exception ex) { SilentCatch.Note(ex, "WikiAgentReadService: live CLI output attribution failed."); }
    _ = TaskEventClients(jobId).SendAsync("cliOutput", jobId, line.Text, line.Stream, line.Timestamp, cliType);
};
cliRouter.OnStarted += (cliType, jobId, exec) =>
    TaskEventClients(jobId).SendAsync("cliStarted", jobId, exec.ProcessId, exec.StartedAt, cliType);
cliRouter.OnFinished += (cliType, jobId, exec) =>
    TaskEventClients(jobId).SendAsync("cliFinished", jobId, exec.ExitCode, exec.DurationSeconds, exec.Status, cliType);
// Plan strip live push: when the agent emits a TodoWrite / update_plan frame the
// runner persists a snapshot; tell the open detail view to re-fetch /plan. Uses
// the same job identifier as cliOutput so the frontend correlates identically.
cliRouter.OnRunEvent += (cliType, jobId, evt) =>
{
    if (evt is CliRunEvent.PlanUpdated)
        TaskEventClients(jobId).SendAsync("planUpdated", jobId, cliType);
};

// Per-CLI startup hook. Claude / Codex / Gemini reap orphans - see
// GenericCliExecutionService.ReattachOnStartup. Must run before any new CLI run
// is started so we never have two processes editing the same repo.
//
// Skipped under a test host: a WebApplicationFactory<Program> in-process boot
// has no "previous backend run" of its own to reap, and the reaper reads a
// PROCESS-SHARED active-jobs file (GetActiveJobsPath falls back to
// <bin>/runtime/active-jobs-*.json when TaskRepository is unset) and calls
// Process.Kill(entireProcessTree) on the recorded PIDs. A stale entry left by
// an earlier run whose PID has since been recycled - on Linux, potentially to
// the test host itself - would be blind-killed, taking the whole run down with
// a "died silently" signature. Boot orphan-reaping belongs to the real,
// long-lived backend, not to ephemeral test boots.
if (!underTestHost)
    cliRouter.ReattachAll();
// A detached ng/esbuild helper is no longer reachable from its original CLI
// PID and therefore has no useful active-jobs entry. At boot there are no live
// runs yet, so reclaim helpers whose command line still points into an
// ephemeral task worktree before pickup starts.
var worktreeOrphanLogger = app.Services.GetRequiredService<ILoggerFactory>()
    .CreateLogger("WorktreeOrphanBootSweep");
if (underTestHost || Environment.GetEnvironmentVariable("ATP_DEV_BACKEND_FROM_FIXTURE") == "1")
{
    // A worktree-path sweep classifies processes by command line and kills the
    // matches - it would classify and kill its own harness: the Playwright node
    // launcher in fixture mode, or the xunit test host under a
    // WebApplicationFactory<Program> boot. Never sweep in either case.
    worktreeOrphanLogger.LogInformation(
        "worktree-orphan-boot-sweep-skipped reason={Reason}",
        underTestHost ? "test-host" : "playwright-fixture");
}
else
{
    WindowsWorktreeOrphanSweeper.Sweep(worktreeOrphanLogger);
}

startupPhases.Checkpoint("wiring");

// Wire up Runner status → SignalR push
var taskRunner = app.Services.GetRequiredService<TaskRunnerService>();
taskRunner.OnRunnerStatusChanged += (projectName, status) =>
    ProjectEventClients(projectName).SendAsync("runnerStatusChanged", projectName, status.Mode, status.ActiveJobId);

app.MapAllEndpoints();
app.MapPost("/api/runner/model-calls/invocations",
    (HttpContext http, ClaimedModelInvocation claim, ModelInvocationPublisher publisher, CancellationToken ct) =>
        http.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal principal
            ? publisher.DeliverClaimAsync(principal, claim, ct)
            : Task.FromResult<IResult>(Results.Unauthorized()))
    .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue)
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(128 * 1024));
app.MapConversationEndpoints();
app.MapHub<TaskHub>("/hubs/jobs");
PublicDemoExecutionRouteInventory.ValidateStartup(
    app,
    app.Services.GetRequiredService<StartupExecutionAdmission>());
startupPhases.Checkpoint("mapEndpoints");

// AGT-4239: deferred repairs start now, beside the hosted services, on their own
// thread. They wait only for the first task index publication (started by the
// TaskAccess boot above), never for the host to report started, so a hosted
// service that awaits a merge during its start cannot deadlock against them.
var startupStopping = app.Lifetime.ApplicationStopping;
var startupRepairDrain = Task.Factory.StartNew(() =>
{
    try
    {
        startupRepairs.Drain(startupPhases,
            ct => app.Services.GetRequiredService<TaskScannerService>().WaitForFirstPublicationAsync(ct),
            startupStopping);
    }
    catch (Exception ex)
    {
        crashRecorder.Record("StartupRepairDrain", ex);
    }
}, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
var hostStartPhase = startupPhases.Begin("HostStart");
app.Lifetime.ApplicationStarted.Register(() =>
{
    hostStartPhase.Dispose();
    _ = startupRepairDrain.ContinueWith(_ => startupPhases.Finish(), TaskScheduler.Default);
});
app.Lifetime.ApplicationStopped.Register(startupPhases.Dispose);

app.Run();
