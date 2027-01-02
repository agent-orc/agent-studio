using AgentStudio.CliHosting.RuntimeAssets;
using AgentStudio.Deploy;
using AgentStudio.Dispatch;
using AgentStudio.Docs;
using AgentStudio.GitHubApp;
using AgentStudio.Improvements;
using AgentStudio.Instructions;
using AgentStudio.Integration;
using AgentStudio.Magazine;
using AgentStudio.TeamMembers;
using AgentStudio.QualityStudio;
using AgentStudio.Quota;
using AgentStudio.Readiness;
using AgentStudio.Reports;
using AgentStudio.Search;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Telemetry;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog;
using Serilog.Events;

if (RuntimeAssetProbe.TryRun(args, typeof(Program).Assembly, out var runtimeAssetProbeExit))
{
    Environment.ExitCode = runtimeAssetProbeExit;
    return;
}

// AGT-5535: backend/Dockerfile stores this answer in the image for the deploy service.
if (args is [VersionFacts.Command])
{
    Console.Out.WriteLine(VersionFacts.Current.ToJson());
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
    AgentStudio.Review.AttemptAuthorityService.DowngradeToSchema6(taskRepository);
    return;
}

if (args is ["--remote-build-test-gate-worker", var remoteGateRequest])
{
    Environment.ExitCode = await AgentStudio.Gates.RemoteGateWorker.RunAsync(remoteGateRequest);
    return;
}

if (args is [AgentStudio.Gates.QuickWarmCopy.KeeperFlag, var quickWarmRoot])
{
    Environment.ExitCode = await AgentStudio.Gates.QuickWarmKeeper.RunProcessAsync(quickWarmRoot);
    return;
}

if (args is ["--pull-build-test-gate-worker", var serverUrl])
{
    Environment.ExitCode = await AgentStudio.Gates.PullGateDaemon.RunAsync(serverUrl);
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

if (HostStartupConfiguration.TryRunBackupOrRootKeyCommand(args)) return;

if (args is [AgentStudio.Gates.BatchGateInstanceInspection.Command, .. var inspectionArgs])
{
    Environment.ExitCode = AgentStudio.Gates.BatchGateInstanceInspection.RunCommand(inspectionArgs, Console.Out);
    return;
}

// AGT-5177: the agent CLI of the work app format (docs/guides/work-apps.md#validate).
if (args is [AgentStudio.WorkApps.WorkAppCommand.Flag, .. var workAppArgs])
{
    Environment.ExitCode = AgentStudio.WorkApps.WorkAppCommand.Run(workAppArgs, Console.Out, Console.Error);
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
    AgentStudio.Infrastructure.State.LocalStateStartup.Prepare(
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
var connectorProfile = ConnectorProfile.IsEnabled(builder.Configuration);

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 2;
    foreach (var raw in (builder.Configuration["Security:TrustedProxyAddresses"] ?? "")
                 .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        // AGT-5030: a CIDR range trusts a proxy whose address the platform assigns,
        // such as an ingress controller pod in the k3s pod network.
        if (raw.Contains('/') && System.Net.IPNetwork.TryParse(raw, out var network))
            options.KnownIPNetworks.Add(network);
        else if (System.Net.IPAddress.TryParse(raw, out var address))
            options.KnownProxies.Add(address);
        else
            throw new InvalidOperationException($"Invalid Security:TrustedProxyAddresses entry: {raw}");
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
// try/catch (TaskRunnerService) and the UnhandledException recorder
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
    // A chat session starts the machine's real Claude Code, Codex or agy.
    // Test hosts keep chat one-shot unless a test selects the session runtime.
    builder.Configuration["Orchestrator:ChatSessionRuntime"] = ChatSessionPolicy.Off;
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
    AgentStudio.Gates.BatchGateStorageRoot.Prepare(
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

// Build the rolling logger and crash recorder before DI so production crash
// handlers can capture exceptions before the host starts.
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
// Drop the default MEL providers (Console/Debug/EventSource) so the operator
// sees a single Serilog-formatted console stream rather than two. The rolling
// backend file logger is re-added explicitly and kept alive via Serilog's
// writeToProviders below.
builder.Logging.ClearProviders();
// DI disposes the test provider even if the host fails to start. Production
// ProcessExit diagnostics still need the sink after logger teardown.
builder.Services.AddSingleton<ILoggerProvider>(_ => new BackendFileLoggerProvider(fileLogSink, ownsSink: underTestHost));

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

// Observing task exceptions is process-wide. File diagnostics belong to
// each backend host. A test host subscribes only after it starts successfully.
ProcessGlobalTaskSafety.EnsureUnobservedTaskExceptionsAreObserved();
if (underTestHost)
    builder.Services.AddSingleton(_ => new ProcessCrashHandlers(crashRecorder, fileLogSink));
else
    new ProcessCrashHandlers(crashRecorder, fileLogSink).Attach(observeProcessExit: true);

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
PreviousRunReport? previousRunReport = null;
if (!underTestHost)
{
    try
    {
        var previousRun = crashRecorder.ClassifyPreviousRunAndArm();
        previousRunReport = previousRun;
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

// AGT-5350: the operations page names the host's stopped services after an unclean stop.
builder.Services.AddSingleton(new AgentStudio.Diagnostics.HostRecovery.BackendPreviousRun(previousRunReport));

var registrationOrder = new StartupServiceRegistrationOrder();
builder.Services.AddAdHoc();
builder.Services.AddAnalysis();
builder.Services.AddBus(registrationOrder);
builder.Services.AddCli(builder.Environment, underTestHost, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddClients(registrationOrder);
AgentStudio.CodeQuality.CodeQualityRegistration.AddCodeQuality(builder.Services);
builder.Services.AddConcept();
builder.Services.AddConfiguration();
builder.Services.AddDeploy(builder.Environment, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddDesign();
AgentStudio.Milestones.MilestonesRegistration.AddMilestones(builder.Services);
AgentStudio.Journal.JournalEndpoints.AddJournal(builder.Services);
AgentStudio.MorningRound.MorningRoundEndpoints.AddMorningRound(builder.Services, publicDemoExecutionProfile, registrationOrder);
AgentStudio.Speech.GeminiEndpoints.AddSpeech(builder.Services, registrationOrder);
AgentStudio.Speech.SpeechEndpoints.AddSpeech(builder.Services, registrationOrder);
AgentStudio.DailyUpdate.DailyUpdateEndpoints.AddDailyUpdate(builder.Services, publicDemoExecutionProfile, registrationOrder);
AgentStudio.Benchmarks.BenchRunRegistration.AddBenchRuns(builder.Services, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddDiagnostics(publicDemoExecutionProfile, registrationOrder);
builder.Services.AddDocs(underTestHost, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddSingleton<AgentStudio.FocusGraph.FocusGraphReader>();
builder.Services.AddSingleton<AgentStudio.FocusGraph.FocusGraphMetrics>();
builder.Services.AddDrift();
builder.Services.AddGates(builder.Configuration, builder.Environment, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddGit(publicDemoExecutionProfile, registrationOrder);
builder.Services.AddGitHubApp(registrationOrder);
builder.Services.AddHostServices(builder.Configuration, registrationOrder);
builder.Services.AddPersistence();
builder.Services.AddState();
builder.Services.AddImprovements(builder.Configuration, builder.Environment, underTestHost, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddInstructions();
builder.Services.AddIntegration(publicDemoExecutionProfile, registrationOrder);
builder.Services.AddMagazine(underTestHost, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddManagement(builder.Environment, underTestHost, registrationOrder);
builder.Services.AddModelRouting();
builder.Services.AddOperator(builder.Configuration, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddOrchestrator(publicDemoExecutionProfile, registrationOrder);
builder.Services.AddTeamMembers(publicDemoExecutionProfile, registrationOrder);
builder.Services.AddTeamEvaluation(publicDemoExecutionProfile, registrationOrder);
builder.Services.AddPipeline(registrationOrder);
builder.Services.AddProjectChat(registrationOrder);
builder.Services.AddProjectGraph();
builder.Services.AddProjectPreview(registrationOrder);
builder.Services.AddProjection(builder.Configuration, registrationOrder);
builder.Services.AddProjects(builder.Configuration, builder.Environment, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddPrompts();
builder.Services.AddPublishing(registrationOrder);
builder.Services.AddQualityStudio(registrationOrder);
builder.Services.AddQuota(builder.Configuration);
builder.Services.AddReadiness(registrationOrder);
builder.Services.AddRegistry(registrationOrder);
builder.Services.AddReports();
builder.Services.AddReview(builder.Configuration, builder.Environment, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddRunner(builder.Configuration, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddRunnerProtocol();
builder.Services.AddRuntime(builder.Configuration, builder.Environment);
builder.Services.AddSearch();
builder.Services.AddSecrets(registrationOrder);
builder.Services.AddSecurity(startupSecurityProfile, registrationOrder);
builder.Services.AddSecurityReview();
builder.Services.AddShared();
builder.Services.AddSupervisor(publicDemoExecutionProfile, registrationOrder);
builder.Services.AddTags(builder.Environment, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddTaskAccess();
builder.Services.AddTasks(builder.Configuration, publicDemoExecutionProfile, registrationOrder);
builder.Services.AddTelemetry(builder.Configuration, registrationOrder);
builder.Services.AddTestRuns();
builder.Services.AddTokens(registrationOrder);
builder.Services.AddWatcher(publicDemoExecutionProfile, registrationOrder);
builder.Services.AddWiki();
registrationOrder.Apply();

// Serialise enums as camelCase strings so the frontend can use string-literal
// unions (e.g. TaskSummaryStatus = 'none' | 'generating' | 'ready' | 'failed')
// instead of numeric values.
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolver = TeamMemberDataNames.ApiResolver;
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
CliRegistration.WarnIfLegacyGeminiPathConfigured(app.Configuration, app.Logger);
using var rootKeyLease = HostStartupConfiguration.AcquireRootKeyLease(app.Configuration, connectorProfile);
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

if (underTestHost)
{
    var crashHandlers = app.Services.GetRequiredService<ProcessCrashHandlers>();
    app.Lifetime.ApplicationStopped.Register(crashHandlers.Dispose);
    // Test process exit belongs to the suite's temp-root cleanup.
    app.Lifetime.ApplicationStarted.Register(() => crashHandlers.Attach(observeProcessExit: false));
}

if (connectorProfile)
{
    await app.RunConnectorProfileAsync();
    return;
}

var networkedSecurityProfile = SecurityProfiles.IsNetworked(app.Configuration);
// AGT-5348: an empty or unreadable access state starts from its newest good
// copy, with an audit entry and a Needs you item. Without a good copy the start
// stops here with one message, and no empty state is created.
try { app.Services.GetRequiredService<AccessSecurityStore>().RecoverDamagedStateAtStart(); }
catch (AccessStateUnrecoverableException exception)
{
    app.Services.GetRequiredService<ILogger<Program>>().LogCritical("{Message}", exception.Message);
    Environment.ExitCode = 1;
    return;
}
catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
{
    app.Services.GetRequiredService<ILogger<Program>>().LogError(exception,
        "The access state could not be checked at start; the first request that reads it retries.");
}
// Load the access state now, so a pending IAM migration (for example the
// operator token rebinding of OP-1) and its audit entries run at start
// rather than on the first request. A state that cannot be read for another
// reason (for example a permission problem) does not stop the host: the load
// retries on every request, and the exception handler answers each of them
// with a 500 until the file is repaired.
if (networkedSecurityProfile)
{
    try { _ = app.Services.GetRequiredService<AccessSecurityStore>().BootstrapRequired; }
    catch (InvalidOperationException exception)
    {
        app.Services.GetRequiredService<ILogger<Program>>().LogError(exception,
            "The access state could not be loaded at start; a pending IAM migration runs on the first request that reads it.");
    }
}
// The local Studio data Git snapshot supplies names for newly created
// members. It must be published before requests or pickup. Its read is
// independent of task layout, so overlap it with the first disk scan.
var primeNaming = Task.Run(() => startupPhases.Run("TeamMemberNamingSettings.Prime",
    () => app.Services.GetRequiredService<TeamMemberNamingSettings>()
        .Prime(app.Services.GetRequiredService<ILogger<TeamMemberNamingSettings>>())));

var projectScopedSignalRProfile = networkedSecurityProfile || publicDemoExecutionProfile;
var includeExceptionDetails = SecurityProfiles.IsLocal(app.Configuration)
    && app.Configuration.GetValue<bool>("ErrorHandling:IncludeExceptionDetails");

app.UseMiddleware<AgentStudio.Diagnostics.ApiLatencyMiddleware>();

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
app.UseTeamMemberRouteAliases();
app.UseRouting();
// Count each request by its route template and caller class (AGT-4739). The
// template comes from the endpoint routing selected; the caller class is read
// after the access middleware below has run.
app.UseMiddleware<AgentStudio.Diagnostics.RouteUsageMiddleware>();
// Every matched GET runs in a Git read scope keyed by its route template, so
// a read that starts Git outside the frozen S1 exceptions is counted, warned
// and, in strict mode, rejected (AGT-3321).
app.UseGitReadRequestGuard(app.Configuration);
// AGT-4977: a save names the change preview it showed; its change record stores it.
AgentStudio.DecisionRecords.StudioChangePreviewScope.UseChangePreviewHeader(app);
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
            || path.StartsWithSegments("/api/runner/team-members")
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
app.UseMiddleware<ArtifactRequestLimitMiddleware>();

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

// A stopped project change can leave the only copy in a hidden folder.
// Restore it before the first publication and the derived lane maps.
var taskStates = app.Services.GetRequiredService<TaskStateMachine>();
var startupPaths = startupPhases.Run("TaskStateMachine.PrepareStateFolders", taskStates.PrepareStateFolders);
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

// Routing and identity repairs must finish before the first pickup or move.
// Test hosts skip them by default and can request the production sweep path
// with Startup:RepairSweeps=true. Recovery (crash recovery, the stale-progress
// archiver, run adoption unless Runner:RunLiveness:Enabled is false) still
// runs. Outside test hosts and Test environments the setting is ignored.
var runRepairSweeps = !(underTestHost || app.Environment.IsEnvironment("Test") || app.Environment.IsEnvironment("Testing"))
    || app.Configuration.GetValue("Startup:RepairSweeps", !underTestHost);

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

// Bind after folder recovery and registry bootstrap so every authority check,
// migration and interrupted-run lookup shares the board's first publication.
// Production recovery must read current disk facts even with a restored board.
var jobIndexCache = app.Services.GetRequiredService<TaskIndexCache>();
var jobStatsMetadataCache = app.Services.GetRequiredService<JobStatsMetadataCache>();
var taskScanner = app.Services.GetRequiredService<TaskScannerService>();
void BootTaskIndex()
{
    taskScanner.SetIndexCache(jobIndexCache);
    taskScanner.SetStatsMetadataCache(jobStatsMetadataCache);
    taskScanner.SetOrchestrationStore(app.Services.GetRequiredService<MonolithOrchestrationStore>());
    startupPhases.Run("TaskAccessHost.Boot", () =>
        app.Services.GetRequiredService<AgentStudio.TaskAccess.ITaskAccessHost>().BootAsync().GetAwaiter().GetResult());
}
if (runRepairSweeps) BootTaskIndex();
var firstPublication = runRepairSweeps
    ? startupPhases.Run("BoardIndex.FirstPublication", jobIndexCache.GetSnapshotPublication)
    : null;
startupPhases.Run("TeamMemberNamingSettings.AwaitPublication", () => primeNaming.GetAwaiter().GetResult());
// The disk lane maps must be complete before recovery can move a card.
// Thin test hosts keep the restored-board path and can start with a held scan.
startupPhases.Run("TaskLayoutIndex.Rebuild", () => taskStates.RebuildLaneMaps(startupPaths,
    firstPublication));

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
    throw;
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

// Git attribution guards merges and pushes until the corresponding repair
// finishes. It does not guard the listener. Only hosts without background
// workers run this queue synchronously for their assertions.
var startupRepairs = app.Services.GetRequiredService<StartupRepairAdmission>();
var deferStartupRepairs = !underTestHost || app.Configuration.GetValue("Startup:HostedServices", false);
void StartupRepair(string name, Action repair, StartupAdmission closes = StartupAdmission.Integration | StartupAdmission.Push)
{
    void Guarded()
    {
        try { repair(); }
        catch (Exception ex) { crashRecorder.Record(name, ex); throw; }
    }
    if (deferStartupRepairs)
    {
        startupRepairs.Enqueue(name, closes, Guarded);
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
// Bound legacy logs before reattachment and expire old attempt shards before
// retention decisions. Restarts skip the inventory and still expire shards.
if (runRepairSweeps) try
{
    startupPhases.Run("CliOutputLogMaintenance",
        () => app.Services.GetRequiredService<CliOutputLogMaintenanceService>().Run());
}
catch (Exception ex)
{
    crashRecorder.Record("CliOutputLogMaintenance", ex);
}

// Reports and legacy Result scaffolds do not decide claim, integration or
// move authority. Run them serially after the listener, behind Git attribution
// so a scaffold can use the repaired integration evidence.
if (runRepairSweeps)
{
    StartupRepair("WarnDuplicateIds", () =>
    {
        using var pin = taskScanner.PinBoardRead(jobIndexCache.TryGetPublished());
        TaskProjectionCards.WarnDuplicateIds(taskScanner.ScanAllJobsWithArchive(),
            app.Services.GetRequiredService<ILogger<Program>>());
    }, StartupAdmission.None);
    StartupRepair("PickupHoldSweep", () =>
    {
        using var pin = taskScanner.PinBoardRead(jobIndexCache.TryGetPublished());
        app.Services.GetRequiredService<PickupHoldSweep>().RunOnce(app.Lifetime.ApplicationStopping);
    }, StartupAdmission.None);
    StartupRepair("ResultDocumentBackfill",
        () => app.Services.GetRequiredService<TaskTransitionService>().BackfillResultsOnBoot(app.Configuration["TaskRepository"]),
        StartupAdmission.None);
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
    throw;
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
    throw;
}

if (!publicDemoExecutionProfile) try
{
    startupPhases.Run("CrashRecoveryService",
        () => app.Services.GetRequiredService<CrashRecoveryService>().RecoverAsync().GetAwaiter().GetResult());
}
catch (Exception ex)
{
    crashRecorder.Record("CrashRecoveryService", ex);
    throw;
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
    throw;
}
// Wait for any recovery invalidation before opening admission. A no-op
// restart reuses the already published generation without a forced disk walk.
if (runRepairSweeps)
    startupPhases.Run("BoardIndex.RecoveryPublication", () => jobIndexCache.GetSnapshot());
else
    BootTaskIndex();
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
// AGT-5341: a watcher overflow or restart may have lost events; rescan now
// instead of waiting for the periodic reconciliation.
watcher.OnWatchError += () => _ = jobIndexCache.QueueReconciliation();
watcher.OnJobChanged += _ => jobStatsMetadataCache.Invalidate();
// AGT-2703: the board ETag needs the events the line above filters out. The
// task index only cares about task.json semantics and folder structure, while
// the board response also projects generated sidecars, so the validator folds
// in a counter over the raw path stream.
app.Services.GetRequiredService<TaskSidecarGeneration>().Attach(watcher);
// AGT-5413: the workspace feed keeps the owner rows of the timelines until one moves.
watcher.OnPathChanged += app.Services.GetRequiredService<TimelineLog>().NotePathChanged;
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

startupPhases.Checkpoint("wiring:notifications");
startupPhases.Run("wiring:WorkbenchSnapshots", () => workbenchHubBroadcaster.InitializeSnapshotsAfterBoot(jobIndexCache));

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

startupPhases.Checkpoint("wiring:bus");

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
// AGT-5469: a written deploy record starts that sweep too, so a green deploy releases its cards at once.
app.Services.GetRequiredService<AgentStudio.Deploy.DeployRecordStore>().Written += operatorDecisionsForTransitions.Wake;

// AGT-5487: a card that leaves its lane takes its waiting delivery out of the
// integration queue at once, not at its turn.
var integrationForTransitions = app.Services.GetRequiredService<RemoteDeliveryIntegrationCoordinator>();
transitionsForRunner.OnJobMoved += (projectName, _, _, _) =>
    integrationForTransitions.WithdrawMovedDeliveries(projectName);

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

startupPhases.Checkpoint("wiring:transitions");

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
startupPhases.Checkpoint("wiring:cliEvents");
if (!underTestHost)
    startupPhases.Run("wiring:CliReattach", () => cliRouter.ReattachAll());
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
    startupPhases.Run("wiring:WorktreeOrphans", () => WindowsWorktreeOrphanSweeper.Sweep(worktreeOrphanLogger));
}

startupPhases.Checkpoint("wiring:processRecovery");

// Wire up Runner status → SignalR push
var taskRunner = app.Services.GetRequiredService<TaskRunnerService>();
taskRunner.OnRunnerStatusChanged += (projectName, status) =>
    ProjectEventClients(projectName).SendAsync("runnerStatusChanged", projectName, status.Mode, status.ActiveJobId);

startupPhases.Checkpoint("wiring:runnerStatus");
// The first runner must see the published skill releases.
startupPhases.Run("WorkspaceSkillStore.InitializeReleases",
    () => app.Services.GetRequiredService<WorkspaceSkillStore>().InitializeReleases());
// Endpoint registration installs the admission checks for claims and moves.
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

// The first grouped read needs the cold token ledger and runtime projections.
// Populate the ordinary single-flight gate while the workspace is still quiet.
if (runRepairSweeps && jobIndexCache.TryGetPublished() is { } board)
{
    try
    {
        startupPhases.Run("Board.GroupedWarmup", () =>
            TaskCrudEndpoints.WarmGroupedBoardAsync(app.Services, board).GetAwaiter().GetResult());
    }
    catch (Exception ex)
    {
        crashRecorder.Record("Board.GroupedWarmup", ex);
        throw;
    }
}

// Admission closed when the Git repairs were queued. Start their dedicated
// worker only after the listener opens. Hosted services can queue integration
// during StartAsync and must leave the admission wait to their worker.
var startupStopping = app.Lifetime.ApplicationStopping;
var hostStartPhase = startupPhases.Begin("HostStart");
app.Lifetime.ApplicationStarted.Register(() =>
{
    hostStartPhase.Dispose();
    _ = Task.Factory.StartNew(() =>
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
        finally
        {
            startupPhases.Finish();
        }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
});
app.Lifetime.ApplicationStopped.Register(startupPhases.Dispose);

app.Run();
