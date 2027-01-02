using AgentStudio.CliHosting.RuntimeAssets;
using AgentRunner;
using AgentStudio.CliHosting;
using System.Runtime.InteropServices;
using System.Diagnostics;

if (RuntimeAssetProbe.TryRun(args, typeof(Program).Assembly, out var runtimeAssetProbeExit))
    return runtimeAssetProbeExit;

if (WindowsProviderBridge.IsBridgeProcess(Environment.ProcessPath, out var bridgeProvider))
    return await WindowsProviderBridge.RunAsync(bridgeProvider, args);

// Standalone agent host. With a task key it performs the RM-5 one-shot run;
// without one (or with --poll) it continuously fills bounded host slots. See
// docs/operations/setup/linux-runner-host.md.

if (args is ["--version"])
{
    Console.WriteLine($"agent-host {RunnerReleaseIdentity.Current}");
    return 0;
}

if (args is ["provider-access-token", var providerSocket])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    return await ProviderFederationHost.RunHelperAsync(providerSocket, Console.Out, deadline.Token);
}

// The help argument makes an older binary exit safely if a unit is rolled
// back before its stop hook is removed.
if (args is ["model-probe-cleanup", "--help"])
{
    ModelAcceptanceProbeProcess.SweepAbandoned(null, Console.Error.WriteLine);
    return 0;
}

if (args is ["host-agent", ..])
{
    using var hostStop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; hostStop.Cancel(); };
    using var hostSigterm = OperatingSystem.IsWindows() ? null
        : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            hostStop.Cancel();
        });
    return await HostAgentSupervisor.ExecuteAsync(args[1..],
        message => Console.Error.WriteLine($"[host-agent] {message}"), hostStop.Token);
}

if (args is ["--request-enrollment", .. var enrollmentOptions])
{
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
    return await RunnerEnrollmentCommand.RequestAsync(enrollmentOptions, Console.Out, Console.Error, stop.Token);
}

if (args is ["--enroll", var installationUrl, var enrollmentCode])
    return await RunnerEnrollmentCommand.RunAsync(
        installationUrl, enrollmentCode, Console.Out, Console.Error, CancellationToken.None);

if (args is ["deploy-poll", ..])
    return await DeployHostCommand.RunAsync(args[1..], CancellationToken.None);

if (args is ["deploy-loop", ..])
{
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
    while (!stop.IsCancellationRequested)
    {
        try { await DeployHostCommand.RunAsync(args[1..], stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
        catch (Exception ex) { Console.Error.WriteLine($"Deploy poll failed: {ex.GetType().Name}"); }
        try { await Task.Delay(TimeSpan.FromSeconds(5), stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
    }
    return 0;
}

// AGT-5350: the Studio outage watch on a second host, and the service report of the Studio host.
if (args is ["studio-watch", ..])
{
    using var watchStop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; watchStop.Cancel(); };
    using var watchSigterm = OperatingSystem.IsWindows() ? null
        : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; watchStop.Cancel(); });
    return await StudioWatchCommand.RunAsync(args[1..], Console.Error, watchStop.Token);
}

if (args is ["host-services-report"])
{
    using var reportStop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; reportStop.Cancel(); };
    try { return await HostServiceReportCommand.RunAsync(Console.Error, reportStop.Token); }
    catch (OperationCanceledException) when (reportStop.IsCancellationRequested) { return 130; }
}

// AGT-3005: every process this host starts, daemon or detached worker, inherits
// the build-server fence, so no dotnet invocation it spawns can leave a reusable
// MSBuild node or MSBuild server behind after its run.
foreach (var (key, value) in WorkerBuildServerHygiene.Variables)
    Environment.SetEnvironmentVariable(key, value);

// AGT-2868 belt and braces: the worker environment already disables MSBuild node
// reuse and the MSBuild server, so there should be nothing left to shut down.
// Asking anyway costs one bounded command per attempt. Only the real detached
// entry point asks for it, so an in-process test that drives the same worker
// loop never shuts down the build servers of the machine running it.
if (args is ["--detached-worker", var detachedSpec])
    return await DurableAgentProcess.RunWorkerAsync(detachedSpec, shutdownBuildServers: true);

if (args is ["--detached-review-worker", var detachedReviewSpec])
    return await DurableReviewProcess.RunWorkerAsync(detachedReviewSpec, shutdownBuildServers: true);

// AGT-W63 I03: offline tooling for the owned runner-host record.
if (args is ["host-record", ..])
    return RunnerHostRecordCommand.Run(args[1..], Console.Out, Console.Error);

// DP-S3: Linux work container executor operations for the host agent.
if (args is ["work-container", ..])
{
    using var workContainerStop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; workContainerStop.Cancel(); };
    using var workContainerSigterm = OperatingSystem.IsWindows() ? null
        : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; workContainerStop.Cancel(); });
    try { return await AgentRunner.WorkContainers.WorkContainerCommand.RunAsync(args[1..], Console.Out, Console.Error, workContainerStop.Token); }
    catch (OperationCanceledException) when (workContainerStop.IsCancellationRequested) { return 130; }
}

// AGT-3231: render, apply and verify the zone network policy on this host.
if (args is ["zone-policy", ..])
    return await ZonePolicyCommand.RunAsync(args[1..], Console.Out, Console.Error, CancellationToken.None);

// AGT-3074: scheduled release-category coverage run, started by agent-coverage-run.timer.
if (args is ["coverage-run", ..])
{
    using var coverageStop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; coverageStop.Cancel(); };
    using var coverageSigterm = OperatingSystem.IsWindows()
        ? null
        : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; coverageStop.Cancel(); });
    try
    {
        return await CoverageRunCommand.RunAsync(args[1..], Console.Out, Console.Error, coverageStop.Token);
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("coverage-run cancelled");
        return 130;
    }
}

if (args is ["code-quality-measure", ..])
{
    return await CodeQualityMeasureCommand.RunAsync(args[1..], Console.Out, Console.Error);
}

if (args is ["post-merge-run", ..])
{
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    using var postMergeSigterm = OperatingSystem.IsWindows() ? null
        : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Cancel(); });
    try { return await PostMergeRunCommand.RunAsync(args[1..], Console.Out, Console.Error, stop.Token); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
}

if (args.Length == 3 && args[0] == "--rebind-provider-auth"
    && args[1] is ("codex" or "claude") && args[2] == "--drained")
{
    try
    {
        var provider = args[1];
        if (System.Diagnostics.Process.GetProcessesByName(provider).Any(process =>
        {
            using (process) return !process.HasExited;
        }))
        {
            Console.Error.WriteLine("Provider workers are still active; complete the drain before rebinding.");
            return 2;
        }
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = TaskCleanContextStore.ResolveRoot(userHome);
        var count = TaskCleanContextStore.RebindProviderCredential(provider, userHome, root,
            () => !System.Diagnostics.Process.GetProcessesByName(provider).Any(process =>
            {
                using (process) return !process.HasExited;
            }));
        Console.WriteLine($"provider-auth-rebound={provider}:{count}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Provider credential rebinding failed: {ex.GetType().Name}");
        return 2;
    }
}

if (args.Length is 3 or 4 && args[0] == "--renew-repository-access"
    && (args.Length == 3 || args[3] == "--drained"))
{
    try
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        return await RepositoryRenewalCommand.RunAsync(args[1], args[2],
            args.Length == 4, Console.In, Console.Out, deadline.Token);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"repository renewal failed: {ex.GetType().Name}");
        return 2;
    }
}

if (args is ["--repository-admin"])
{
    try
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        return await RepositoryRenewalCommand.RunAdminAsync(Console.In, Console.Out, deadline.Token);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"repository administration failed: {ex.GetType().Name}");
        return 2;
    }
}

// AGT-5033: a coding or review role on k3s runs as a pod. The daemon enrolls
// as one of its role's slot identities; the readiness probe (pod-ready) and
// the preStop hook (pod-drain) find that slot by pod name.
var podSettings = args is ["--poll"] or ["pod-ready"] or ["pod-drain", ..]
    ? RunnerPodSettings.FromEnvironment(Environment.GetEnvironmentVariable)
    : null;
if (args is ["pod-ready"] or ["pod-drain", ..])
{
    if (podSettings is null)
    {
        Log($"{args[0]} runs only in a runner pod ({RunnerPodSettings.ReleaseImageVariable} is not set).");
        return 2;
    }
    var ownedSlot = RunnerPodSlots.FindOwned(podSettings);
    if (args is ["pod-ready"])
        return RunnerPodRelease.ReadyExitCode(podSettings, ownedSlot, Log);
    if (ownedSlot is null || !RunnerPodRelease.OpenedAdmission(podSettings, ownedSlot))
    {
        // Its daemon never started, so no acknowledgement would ever come.
        Log("pod-drain: this pod never opened claim admission, so it has no attempts to settle");
        return 0;
    }
    foreach (var (key, value) in ownedSlot.Environment())
        Environment.SetEnvironmentVariable(key, value);
    var (drainOptions, _, _, _) = RunnerOptions.Parse(args[1..]);
    return await RunnerPodRelease.DrainAsync(drainOptions, Log, CancellationToken.None);
}
using var podSlot = podSettings is null
    ? null
    : await RunnerPodSlots.AcquireAsync(podSettings, Log, CancellationToken.None);
if (podSlot is not null)
{
    foreach (var (key, value) in podSlot.Environment())
        Environment.SetEnvironmentVariable(key, value);
}

RunnerOptions options;
string? taskKey;
bool once;
bool help;
try
{
    (options, taskKey, once, help) = RunnerOptions.Parse(args);
}
catch (ArgumentException ex) when (ex.ParamName == ProviderProcessAdmission.CodexLimitSetting)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
if (!help)
{
    var signIns = ProviderProcessAdmission.ForHost(log: Log);
    signIns.MigrateLegacyCodexHome();
    signIns.SeparateCodexCredentials();
}

void Log(string message) => Console.Error.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] [agent-host] {message}");

// Capability advertisements distinguish binary presence from provider login.
// Keep the process boundary in the composition root and let the cached probe
// decide when each bounded, low-contention status command needs to run.
//
// The probe must never share config or session context with an active coding
// run: same CLAUDE_CONFIG_DIR/CODEX_HOME plus the same working directory means
// the same `<home>/projects/<cwd>` session store, and a status command that
// lands there can read back a live run's transcript instead of an auth answer
// (AGT-2823). Each provider gets its own stable, linked-credential clean-context
// home - identical isolation to a task's clean home, just keyed by a fixed
// identity instead of a task id - so the OAuth refresh still writes through
// but no project transcript or history ever lands in it. Each invocation holds
// the sweep lock until the probe finishes and links credentials from a later
// first login (AGT-3216).
var authProbeContexts = new ProviderAuthProbeContexts(
    provider =>
    {
        var sourceHome = provider == "codex" ? ProviderProcessAdmission.ForHost().EntryOne : null;
        return TaskCleanContextStore.Acquire(provider, ProviderAuthProbe.CleanContextIdentity, runnerManaged: true,
            sourceHome: sourceHome is not null && File.Exists(Path.Combine(sourceHome, "auth.json")) ? sourceHome : null);
    },
    Log);
using var client = new TaskServerClient(options);
using var shutdown = new CancellationTokenSource();

CodexPoolProbe.UseStatusLauncher((binary, home, ct) => ProcessRunner.RunAsync(binary, ["login", "status"],
    environment: new Dictionary<string, string?> { ["CODEX_HOME"] = home }, ct: ct));

ProviderAuthProbe.Shared.UseLauncher(
    async (fileName, arguments, ct) =>
    {
        var invocation = ProviderAuthProbe.LowPriorityInvocation(fileName, arguments);
        var provider = RunnerCapabilityProbe.Provider(fileName);
        var pool = provider == "codex" ? ProviderProcessAdmission.ForHost(log: Log) : null;
        using var statusPlace = pool?.TryCodexProbe(1);
        if (pool is not null && statusPlace is null && File.Exists(Path.Combine(pool.EntryOne, "auth.json")))
            return new ProcessResult(1, "", "Codex status probe deferred because all places are in use.");
        using var context = authProbeContexts.Acquire(provider);
        if (provider == "codex" && context is null)
            return new ProcessResult(1, "", "Codex auth.json symbolic link unavailable for status probe.");
        var environment = context?.Environment.ToDictionary(kv => kv.Key, kv => (string?)kv.Value)
            ?? new Dictionary<string, string?>();
        // A device sign-in probes its unverified Claude token in this child only (AGT-3225).
        if (ProviderAuthEnvironment.TryGetForCli(provider, out var authName, out var authValue))
            environment[authName] = authValue;
        return await ProcessRunner.RunAsync(
            invocation.FileName,
            invocation.Arguments,
            workingDirectory: context?.HomePath,
            environment: environment,
            ct: ct);
    },
    Log,
    shutdown.Token);

// A real request uses the same configured CLI selection and CAR execution
// route as coding work, read-only and in the probe's protected clean context
// with no repository prompt.
using var providerStatusHttp = new HttpClient();
ProviderAuthProbe.Shared.UseRealRequest(
    async (fileName, statusArguments, ct) =>
    {
        var provider = RunnerCapabilityProbe.Provider(fileName);
        using var probePlace = provider == "codex" ? ProviderProcessAdmission.ForHost(log: Log).TryCodexProbe(1) : null;
        if (provider == "codex" && probePlace is null)
            return new ProcessResult(1, "", "Codex request probe deferred because no sign-in place is available.");
        using var context = authProbeContexts.Acquire(provider);
        if (context is null)
            return new ProcessResult(1, "", "provider probe clean context or credential link unavailable");
        var selection = CliSelection.Resolve(options, new RunSpecDto(CliType: provider));
        if (!string.Equals(selection.FileName, fileName, StringComparison.Ordinal))
            return new ProcessResult(1, "", "configured CLI mismatch");
        var root = Path.Combine(context.HomePath, ".provider-real-probe");
        return await ProviderRealRequestHostFlight.RunAsync(
            Path.Combine(context.HomePath, ".provider-real-probe.lock"),
            async deadline =>
            {
                // An empty scratch repository: codex exec refuses a working
                // directory outside Git, and no application checkout is exposed.
                var workspace = Path.Combine(root, "workspace");
                var worker = Path.Combine(root, "worker");
                Directory.CreateDirectory(workspace);
                Directory.CreateDirectory(worker);
                if (!Directory.Exists(Path.Combine(workspace, ".git")))
                {
                    var init = await ProcessRunner.InitializeGitRepositoryAsync(workspace, deadline);
                    if (!init.Success)
                        return (new ProcessResult(1, "", "probe workspace unavailable"), false, false);
                }
                // The probe deadline stops the CLI, so the host-local lock is
                // released when it exits instead of when CAR's own timeout fires.
                return await CarWorkerExecution.RunAsync(
                    new DetachedJobSpec(
                        fileName, [], workspace,
                        "Reply with OK. Do not use tools or access files.",
                        worker,
                        (int)ProviderAuthProbe.DefaultTimeout.TotalSeconds - 5,
                        selection.CliType, selection.Model, selection.ThinkingLevel,
                        CodingAgentRunner.Model.CliPermissionModes.ReadOnly,
                        CodingAgentRunner.Model.CliContextModes.Clean,
                        RunId: ProviderAuthProbe.CleanContextIdentity,
                        CleanContextKey: ProviderAuthProbe.CleanContextIdentity),
                    worker,
                    (_, _) => { },
                    stopToken: deadline, borrowedCleanContext: context);
            },
            ct);
    },
    ProviderStatusIncidentAdapter.Official(providerStatusHttp),
    client.ReadProviderComparisonAsync,
    options.Hostname);
ProviderAuthProbe.Shared.UseCanaryPermit(client.ReserveProviderCanaryAsync);
ProviderAuthProbe.Shared.UseLiveProbeAdmission(client.AdmitLiveProbeAsync);

// An operator-supplied generation labels an environment login. Otherwise the
// daemon session is the fallback identity; completed device logins invalidate
// its cached model verdicts, and session-bound ready verdicts are rechecked.
var environmentCredentialGeneration = $"daemon-session:{Guid.NewGuid():N}";
string? ModelProbeCredentialGeneration(string provider)
{
    var credential = ProviderCredentialMonitor.Inspect(provider);
    return credential.CredentialGeneration
           // A CLI can authenticate through a store the metadata reader does
           // not recognize. Keep probing that login instead of advertising
           // every named model as unknown forever. Session evidence is
           // periodically rechecked in RunnerModelAcceptanceProbe.
           ?? environmentCredentialGeneration;
}
RunnerModelAcceptanceProbe.Shared.Configure(
    async (provider, model, ct) =>
    {
        using var place = provider == "codex" ? ProviderProcessAdmission.ForHost(log: Log).TryCodexProbe(1) : null;
        if (provider == "codex" && place is null)
            return new ProcessResult(1, "", "Codex model probe deferred because no sign-in place is available.");
        return await ModelAcceptanceProbeProcess.RunAsync(options, authProbeContexts, provider, model, ct);
    },
    ModelProbeCredentialGeneration,
    quotaRefused: (provider, result, retry) =>
    {
        if (provider is "claude" or "codex")
            ProviderAuthProbe.Shared.RecordProcessResult(
                provider == "codex" ? options.CodexCliBin : options.ClaudeCliBin, result, usageRetry: retry);
    },
    timeout: TimeSpan.FromSeconds(options.ModelAcceptanceProbeTimeoutSeconds));

if (help)
{
    PrintUsage();
    return 0;
}

var daemonMode = taskKey is null || !once;
Log($"agent-host starting: server={options.ServerUrl} role={options.Role} engine=car mode={(daemonMode ? "daemon" : "one-shot")} task={taskKey ?? "(assigned projects)"}");
var codingDaemon = !options.HealthCheckOnly && daemonMode && options.Role == "coding";
long shutdownStarted = 0;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Log(daemonMode
        ? "shutdown requested (Ctrl+C); draining daemon without stopping detached jobs..."
        : "shutdown requested (Ctrl+C); cancelling one-shot run...");
    Interlocked.CompareExchange(ref shutdownStarted, Stopwatch.GetTimestamp(), 0);
    shutdown.Cancel();
};
using var sigterm = !OperatingSystem.IsWindows()
    ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
        context.Cancel = true;
        Log(daemonMode
            ? "planned shutdown requested (SIGTERM); stopping claims and flushing durable slot state..."
            : "shutdown requested (SIGTERM); cancelling one-shot run...");
        if (daemonMode && options.Role == "review")
        {
            var busy = ReviewDrainGuard.Inspect(options.StateDir);
            if (busy.Busy > 0)
                Log($"{busy.Busy} review slot(s) are busy at shutdown "
                    + $"({string.Join(", ", busy.BusyAttemptIds)}). {ReviewDrainGuard.DrainHint}");
        }
        Interlocked.CompareExchange(ref shutdownStarted, Stopwatch.GetTimestamp(), 0);
        shutdown.Cancel();
    })
    : null;

// Restart guard and drain are host-local operator commands: each closes claim
// admission through a request-id marker without touching the Task Server.
// agent-runner-deploy holds the guard marker through old-MainPID exit.
if (options.RestartGuardOnly || options.DrainOnly)
{
    if (options.Role != "review")
    {
        Log("--drain and --restart-guard apply to the Remote Review Executor only (--role review).");
        return 2;
    }
    return options.RestartGuardOnly
        ? await ReviewDrainCommand.RunRestartGuardAsync(options, Log, shutdown.Token)
        : await ReviewDrainCommand.RunDrainAsync(options, Log, shutdown.Token);
}


// Readiness probe (--health-check): confirm the Task Server is reachable over the
// tunnel and exit, without touching a task. This is the check the reverse-tunnel
// service runs so a down connection is reported once and cleanly (exit 4) instead
// of cascading through a launch attempt. No task key is required.
if (options.HealthCheckOnly)
{
    var health = await client.ProbeHealthAsync(shutdown.Token);
    if (health is null)
    {
        Log($"health-check ok: task server reachable at {options.ServerUrl}");
        return 0;
    }
    Log($"health-check failed: cannot reach the task server at {options.ServerUrl} ({health}). " +
        "The reverse tunnel / autossh service is likely down.");
    return 4;
}


try
{
    // A host supervisor can restart after a crash while its prior child is
    // still alive. The role-local lock keeps the replacement from registering
    // or reattaching until that exact executor process has exited; the
    // replacement waits for it instead of exiting into a restart loop (AGT-5333).
    using var hostAdapterLock = options.HostAdapter && daemonMode && options.Role is "coding" or "review" or "post" or "gate"
        ? await HostAdapterStartup.AcquireAdapterLockAsync(
            Path.Combine(options.StateDir, $"host-{options.Role}-adapter.lock"), Log, shutdown.Token)
        : null;
    // IP-1: a run target talks to Studio's deploy routes only, never to Task
    // Server work queues, and opens no listener.
    if (options.Role == "run-target")
    {
        if (!daemonMode)
            throw new ArgumentException("Run target runs as a polling service and does not accept coding task keys.");
        var runTarget = AgentRunner.RunTargets.RunTargetOptions.From(options, Environment.GetEnvironmentVariable);
        using var studio = new HttpClient(TaskServerClient.CreateServiceHandler(options))
        {
            BaseAddress = new Uri(options.ServerUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(options.ServerRequestTimeoutSeconds),
        };
        studio.DefaultRequestHeaders.TryAddWithoutValidation("X-Principal-Consumer-Id", options.RunnerId);
        if (options.HostCertificateFile is null && !string.IsNullOrWhiteSpace(options.AuthToken) && string.IsNullOrWhiteSpace(options.AuthTokenFile))
            studio.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", options.AuthToken);
        await AgentRunner.RunTargets.RunTargetDaemon.Create(runTarget, studio, Log).RunAsync(shutdown.Token);
        Log("run-target daemon stopped");
        return 0;
    }
    if (daemonMode && options.Role is ("coding" or "review"))
        ModelAcceptanceProbeProcess.SweepAbandoned(options.Role, Log);
    if (podSlot is not null)
    {
        if (options.Role is not ("coding" or "review"))
        {
            Log($"runner pods carry the coding or review role, not {options.Role}");
            return 2;
        }
        // Claim admission stays closed until the pod acknowledges the exact
        // release: no daemon, and so no claim, starts before this returns 0.
        var acknowledged = await RunnerPodRelease.AcknowledgeAsync(podSettings!, podSlot, client,
            RunnerReleaseIdentity.CurrentIdentity, RunnerPodRelease.RunnerVersion, Log, shutdown.Token);
        if (acknowledged != 0) return acknowledged;
    }
    else
    {
        // A daemon outlives a short Task Server outage at start instead of
        // exiting; a real release or protocol mismatch still refuses at once.
        if (daemonMode)
            await HostAdapterStartup.EnsureCompatibleWithRetryAsync(
                client.EnsureCompatibleAsync, options.PollSeconds, Log, shutdown.Token);
        else
            await client.EnsureCompatibleAsync(shutdown.Token);
    }
    options.EnrolledRepositoryIdentity = client.UsesEnrolledRepositoryIdentity;
    RepositoryCredentialRouting.Configure(options.StateDir, options.Role, options.EnrolledRepositoryIdentity);
    if (options.Role == "review" && !options.EnrolledRepositoryIdentity)
        _ = ReviewRepositoryCredentials.Load(options.ReviewGitCredentialsFile);
    // The host polls for device-login commands independently of task slots.
    // Only coding and review service identities own provider CLI homes.
    var deviceLoginPoll = daemonMode && options.Role is ("coding" or "review")
        ? new DeviceLoginPoller(client, Log, options.StateDir, options.CodexCliBin, options.ClaudeCliBin)
            .RunAsync(shutdown.Token)
        : Task.CompletedTask;
    _ = deviceLoginPoll.ContinueWith(task => Log($"device-login poll stopped: {task.Exception?.GetBaseException().GetType().Name}"),
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    if (options.Role == "gate")
    {
        if (!daemonMode)
            throw new ArgumentException("Gate Executor runs as a polling service and does not accept coding task keys.");
        await new RemoteGateDaemon(options, client, Log).RunAsync(shutdown.Token);
        Log("gate daemon stopped");
        return 0;
    }
    // The role's token files belong to this process alone: a second process with
    // the same role on this state folder would replace them (1 November 2026).
    using var repositoryCredentialOwnership = ClaimRepositoryCredentials();
    if (repositoryCredentialOwnership is not null)
    {
        var repositoryCredentials = new RepositoryCredentialSync(options, client, Log);
        RepositoryCredentialRouting.Attach(repositoryCredentials);
        // Before the first registration: review capabilities name the repositories it finds.
        using var firstSync = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        firstSync.CancelAfter(TimeSpan.FromSeconds(30));
        try { await repositoryCredentials.SyncOnceAsync(firstSync.Token); }
        catch (OperationCanceledException) when (!shutdown.IsCancellationRequested)
        {
            Log("repository-credentials first sync timed out; the background sync keeps trying");
        }
        if (daemonMode) _ = repositoryCredentials.PollAsync(shutdown.Token);
    }
    if (options.Role == "post")
    {
        if (!daemonMode)
            throw new ArgumentException("Post-work Executor runs as a polling service and does not accept coding task keys.");
        var postOptions = PostWorkHostOptions.From(Environment.GetEnvironmentVariable, OperatingSystem.IsWindows());
        await client.RegisterAsync(options.RunnerName, "post-work-executor", shutdown.Token);
        IPostWorkStepExecutor postExecutor = postOptions.Executor == AgentStudio.TaskServer.Contracts.PostWorkExecutorKinds.Container
            ? new ContainerPostWorkStepExecutor(postOptions, Log)
            : new ProcessPostWorkStepExecutor(Log);
        await new PostWorkDaemon(new TaskServerPostWorkAuthority(client, options.Hostname), postExecutor,
                options.RunnerId, () => client.RunnerInstanceId, options.StateDir, postOptions.LeaseSeconds,
                TimeSpan.FromSeconds(Math.Max(1, options.PollSeconds)), Log)
            {
                HoldPhysicalLaunch = client.HoldPhysicalLaunch,
                AuthorCheckWorker = OperatingSystem.IsLinux()
                    ? new AuthorCheckWorker(client, postOptions, AuthorCheckWorker.Configured
                        ? Environment.GetEnvironmentVariable("RUNNER_AUTHOR_CHECK_BASE") : null)
                    : null,
            }.RunAsync(shutdown.Token);
        Log("post-work daemon stopped");
        return 0;
    }
    if (options.Role == "integration")
    {
        if (!daemonMode)
            throw new ArgumentException("Integration Executor runs as a polling service and does not accept coding task keys.");
        await new RemoteIntegrationDaemon(options, client, Log).RunAsync(shutdown.Token);
        Log("integration daemon stopped");
        return 0;
    }
    if (options.Role == "review")
    {
        if (!daemonMode)
            throw new ArgumentException("Remote Review Executor runs as a polling service and does not accept coding task keys.");
        await new RemoteReviewDaemon(options, client, Log).RunAsync(shutdown.Token);
        Log("review daemon stopped");
        podSlot?.ReleaseIfSettled(options.Role, Log);
        return 0;
    }
    if (daemonMode)
    {
        await new RemoteRunnerDaemon(options, client, Log).RunAsync(shutdown.Token);
        if (codingDaemon) LogCodingDaemonStopped();
        else Log("daemon stopped");
        podSlot?.ReleaseIfSettled(options.Role, Log);
        return 0;
    }

    var exitCode = await new RemoteTaskRunner(options, client, Log).RunAsync(taskKey!, shutdown.Token);
    Log($"done, exit code {exitCode}");
    return exitCode;

    RepositoryCredentialOwnership? ClaimRepositoryCredentials()
    {
        if (options.Role == "post" || !daemonMode && !options.EnrolledRepositoryIdentity) return null;
        try { return RepositoryCredentialOwnership.Claim(options.StateDir, options.Role, options.RunnerId); }
        catch (RepositoryCredentialCollisionException) when (!daemonMode)
        {
            // A daemon owns renewal. A one-shot run can read the same role store.
            return null;
        }
    }
}

catch (OperationCanceledException) when (codingDaemon && shutdown.IsCancellationRequested)
{
    LogCodingDaemonStopped();
    return 0;
}
catch (OperationCanceledException)
{
    Log("cancelled");
    return 130; // 128 + SIGINT
}
catch (TaskServerException ex) when (HostAdapterExitCodes.IsCompatibilityRefusal(ex))
{
    Log($"task server refused this release or protocol: {ex.Message}");
    return HostAdapterExitCodes.CompatibilityHeld;
}
catch (TaskServerException ex)
{
    Log($"task server error: {ex.Message}");
    return HostAdapterExitCodes.TaskServerUnavailable;
}
catch (RepositoryCredentialCollisionException ex)
{
    Log($"refusing to start: {ex.Message}");
    return 2;
}
catch (HttpRequestException ex)
{
    Log($"could not reach the task server at {options.ServerUrl}: {ex.Message}");
    return HostAdapterExitCodes.TaskServerUnavailable;
}
catch (Exception ex)
{
    Log($"unhandled error: {ex}");
    return 1;
}

void LogCodingDaemonStopped()
{
    var started = Interlocked.Read(ref shutdownStarted);
    Log(started == 0 ? "daemon stopped" : $"coding daemon shutdown complete elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
}

static void PrintUsage()
{
    Console.Error.WriteLine("""
        agent-host - standalone remote task host (RM-5)

        Usage:
          agent-host <TASK-KEY> [options]   (one-shot run of a card already in Progress)
          agent-host --task <TASK-KEY> [options]
          agent-host --poll [options]
          agent-host --request-enrollment <installation-url> --name <name> --purpose coding|review|deploy [--project <id>]...
          agent-host --enroll <installation-url> <one-time-code>
          agent-host --health-check [--server <url>]
          agent-host --drain --role review [--drain-timeout-seconds <n>]
          agent-host --restart-guard --role review [--hold-admission] [--force]
          agent-host pod-ready
          agent-host pod-drain [--drain-timeout-seconds <n>]

        Most configuration comes from environment variables (see the runbook,
        docs/operations/setup/linux-runner-host.md). Command-line flags override:

          --health-check          Probe the Task Server and exit (0 reachable,
                                  4 not). Readiness check for the tunnel service.
          --drain                 Stop claiming reviews, wait for the running
                                  ones, then stop the daemon (0 drained,
                                  3 refused/timed out). Start it later through
                                  the guarded deploy helper.
          --restart-guard         Report whether stopping now would discard
                                  review gate work (0 safe, 3 refused).
          --hold-admission        Keep an accepted restart guard closed until
                                  the replacement helper stops the old daemon.
          --force                 Let --restart-guard pass on busy slots.
          pod-ready               Readiness probe of a runner pod on k3s: 0 once
                                  the pod holds a slot and acknowledged the
                                  release of its image annotation, 1 otherwise.
          pod-drain               preStop hook of a runner pod: stop claiming,
                                  let the running attempts settle under their
                                  leases (0 settled, 3 timed out). Pod mode is
                                  on when RUNNER_POD_RELEASE_IMAGE is set
                                  (docs/operations/agt-dev/install.md).
          --drain-timeout-seconds <n>
                                  Drain wait bound     (RUNNER_DRAIN_TIMEOUT_SECONDS, default 3600)
          --review-release-drain 1
                                  Finish adopted reviews that run a superseded
                                  agent-host release before claiming again; the
                                  adopted workers are never killed
                                             (RUNNER_REVIEW_RELEASE_DRAIN)
          --version               Print release version and Git SHA, then exit.
          --server <url>          Task Server base URL       (RUNNER_SERVER_URL)
          --runner-id <id>        Stable runner identity     (RUNNER_ID)
          --runner-name <name>    Board-facing runner name   (RUNNER_NAME)
          --role <coding|review|gate|integration|run-target>
                                  Separate service role (RUNNER_ROLE)
          --client-id <id>        Attribution label only     (RUNNER_CLIENT_ID)
          --git-remote <url>      Startup probe/one-shot URL  (RUNNER_GIT_REMOTE)
          --git-push-remote <url> Probe/one-shot push URL     (RUNNER_GIT_PUSH_REMOTE)
          --branch <name>         Branch to check out         (RUNNER_BRANCH)
          --base-branch <name>    Fallback branch             (RUNNER_BASE_BRANCH)
          --workdir <path>        Checkout + results dir      (RUNNER_WORKDIR)
          --review-workdir <path> Disposable review root      (RUNNER_REVIEW_WORKDIR)
          --state-dir <path>      Durable slot/process state  (RUNNER_STATE_DIR)
          RUNNER_CLAIM_MAX_LOAD_PER_CORE                      Bootstrap load/core threshold (default 1.5);
                                                              a central value in Studio wins
          --post-merge-max-load-per-core <n>
                                  Load/core up to which an after-merge check
                                  starts here, 0.1 to 4.0, default 0.5
                                             (RUNNER_POST_MERGE_MAX_LOAD_PER_CORE)
          --post-merge-dedicated  Set this host aside for after-merge checks
                                             (RUNNER_POST_MERGE_DEDICATED)
          RUNNER_LOAD_GATE_SUSTAINED_SECONDS                  High-load window (default 120)
          --cli-type <type>       Default provider            (RUNNER_CLI_TYPE, claude|codex)
          --claude-cli <bin>      Claude card binary           (RUNNER_CLAUDE_CLI_BIN)
          --codex-cli <bin>       Codex card/chat binary       (RUNNER_CODEX_CLI_BIN)
          RUNNER_CODEX_RUNS_PER_SIGN_IN                        Heavy Codex runs per sign-in (1 to 6, default 3)
          --auth-token-file <p>   Protected credential file  (RUNNER_AUTH_TOKEN_FILE)
          --host-certificate-file <p>
                                  Private host identity PEM (RUNNER_HOST_CERTIFICATE_FILE)
          --tls-certificate-sha256 <hex>
                                  Private-CA/rehearsal certificate pin
                                                            (RUNNER_TLS_CERTIFICATE_SHA256)
          --ttl <seconds>         Requested lease TTL         (RUNNER_TTL_SECONDS)
          --max-parallelism <n>   Bootstrap/fallback host slots (RUNNER_MAX_PARALLELISM, default 2)
          RUNNER_HOST_CODING_SLOTS / RUNNER_HOST_REVIEW_SLOTS
                                  Host slot split both roles read for the
                                  per-worker resource envelope (default: this
                                  service's own RUNNER_MAX_PARALLELISM each).
                                  12 cores across 2+2 slots is 3 cores per slot.
          RUNNER_WORKER_CPU_BURST How far above its fair share one worker may
                                  burst on an otherwise idle host (default 2.0)
          --worker-envelope 0     Start detached workers without a per-worker
                                  cgroup                  (RUNNER_WORKER_ENVELOPE)
          --poll-seconds <n>      Empty-queue poll delay       (RUNNER_POLL_SECONDS, default 5)
          --work-container-git-read-task <TASK-KEY>
                                  Run the Git-read checkout canary for this coding claim
                                                               (RUNNER_WORK_CONTAINER_GIT_READ_TASK)
          --server-request-timeout-seconds <n>
                                  Per-request Task Server cap  (RUNNER_SERVER_REQUEST_TIMEOUT_SECONDS, default 60)
          --idle-watchdog-minutes <n>
                                  Exit after a slot-free poll stall
                                                               (RUNNER_IDLE_WATCHDOG_MINUTES, default 5)
          --poll                  Run continuously (also the default without a task key)
          -h, --help              Show this help

        RUNNER_* remains the bootstrap-compatible environment prefix and takes
        precedence. Every setting also accepts its matching AGENT_HOST_* alias.
        """);
}
