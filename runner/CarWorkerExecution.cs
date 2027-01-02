using System.Text;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using CodingAgentRunner;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Adapters;
using CodingAgentRunner.Delegation;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;
using Microsoft.Extensions.Logging;
// The runner's own wire model also declares a CliOutputLine; the CAR event
// payload type must resolve to the library's.
using CarOutputLine = CodingAgentRunner.Model.CliOutputLine;

namespace AgentRunner;

/// <summary>
/// The CAR execution engine inside the detached worker. The worker process
/// stays the durability boundary: <see cref="DurableAgentProcess"/> owns spawn,
/// reattach, <c>output.jsonl</c> and <c>result.json</c>. This class drives the CLI through
/// <see cref="ICliDriver"/> (descriptor-built argv, structured events, typed
/// outcome). No raw coding-CLI spawn exists in the Runner.
///
/// <para>Host integration choices retained from the migration:</para>
/// <list type="bullet">
///   <item><b>stream-json</b> replaces plaintext output (P5 divergence is pinned
///   in the parity fixtures, not discovered in production).</item>
///   <item><b>Permission injection</b>: the card's <c>permissionMode</c> becomes a
///   CLI flag; absent means YOLO (the zielbild default), where the host config used
///   to decide silently.</item>
///   <item><b>Clean context</b>: the card's <c>contextMode</c> selects a stable,
///   task-isolated config home from the shared host store. Managed Claude
///   runs use the daemon credential rather than linking a native file.</item>
///   <item><b>Prompt on stdin</b> is preserved via CAR-A
///   (<see cref="ClaudePromptTransport.Stdin"/>) — no argv-length or
///   <c>/proc/&lt;pid&gt;/cmdline</c> regression.</item>
///   <item><b>Delegation off, git guard off</b>: remote agents author their own
///   commits (the host owns push + salvage), and T1 changes exactly the two
///   behaviours above — a runner-materialized subagent set or a newly blocking
///   git wrapper would each be a third, undecided jump.</item>
/// </list>
/// </summary>
internal static class CarWorkerExecution
{
    /// <summary>Grace the worker allows CAR to classify and report after a stop request.</summary>
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(30);

    private const string CodexUnattendedInstructions =
        "This coding session runs unattended. Nobody can be reached while a command runs. " +
        "For commands that may take longer than 30 seconds, use one exec tool script with a " +
        "long yield_time_ms and a write_stdin loop inside it, as shown in AGENTS.md. " +
        "Waiting for many minutes inside that script is expected. Give the shell command a timeout. " +
        "Do not use separate sleep, wait, or empty write_stdin calls to check a running command.";

    /// <summary>
    /// Drive one CLI run for <paramref name="spec"/> through CAR and return the
    /// same shape the legacy engine produced, so <c>result.json</c> and the
    /// classification stack downstream stay byte-compatible.
    /// <paramref name="optionsCustomizer"/> is a test seam: it receives the
    /// production-built options and may swap the binary paths / inject a fixture
    /// spawner - so the parity tests exercise exactly the production settings
    /// (stdin transport, delegation off, guard off) minus the real binary.
    /// <paramref name="stopToken"/> is a caller deadline: when it fires, the CLI
    /// is stopped exactly like the watchdog stops it, so the run does not outlive
    /// a caller that has already returned.
    /// </summary>
    private static ModelInvocationCapture CaptureSession(CodexCaptureRegistration authority, DetachedJobSpec spec,
        string cli, Action<string> log)
    {
        var id = Guid.NewGuid().ToString("N");
        var stream = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
        var launch = new CodexCallLaunch(stream, authority.ProjectId, authority.RunId, authority.LeaseId,
            authority.InstanceId, authority.HostId, authority.Fence, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            null, null, ConflictResolution: authority.ConflictResolution, TechnicalRetry: authority.TechnicalRetry);
        var outbox = new ModelInvocationOutbox(authority.StateRoot, $"coding:{authority.RunnerId}", log);
        return new(cli, (usage, ready) => outbox.Save(id, usage, ready, item =>
            new CodingModelInvocation(id, launch, cli, spec.Model, spec.ThinkingLevel, item, authority.CardMode)), "session");
    }

    public static async Task<(ProcessResult Result, bool TimedOut, bool LaunchFailed)> RunAsync(
        DetachedJobSpec spec,
        string workerDirectory,
        Action<string, string> append,
        Func<CliOptions, CliOptions>? optionsCustomizer = null,
        string? cleanContextRoot = null,
        IReadOnlyList<string>? extraCliArguments = null,
        CancellationToken stopToken = default,
        bool unattendedCoding = false,
        string? cleanContextUserHome = null,
        Action<MechanicalContextFallback>? onContextFallback = null,
        Action<ProcessStartInfo>? prepareLinuxProcess = null,
        Action? onLinuxProcessStarted = null,
        Action<RunStopReason>? stopLinuxProcess = null,
        TaskCleanContextLease? borrowedCleanContext = null,
        StatusCommandGuard? statusGuard = null, ProviderProcessAdmission? processAdmission = null,
        ReviewCodexActivity? reviewActivity = null)
    {
        var cliType = CliSelection.NormalizeCliType(spec.CliType) ?? CliSelection.ClaudeCli;
        var permission = CliPermissionModes.Normalize(spec.PermissionMode);
        if (cliType == CliSelection.GeminiCli && permission == CliPermissionModes.WorkspaceWrite
            && !await AgySandboxProbe.Shared.IsReadyAsync(spec.FileName, stopToken))
            return Refuse(AgySandboxProbe.Unavailable, "The sandboxed tool returned no proof.", launchFailed: true);

        var checkout = cliType == CliSelection.GeminiCli && permission == CliPermissionModes.ReadOnly
            ? new AgyReadOnlyCheckout(spec.WorkingDirectory) : null;
        if (checkout is null)
            return await RunTurnAsync();

        try
        {
            if (!await checkout.CaptureAsync(stopToken))
                return Refuse(AgyReadOnlyCheckout.CheckUnavailable, "A read-only turn requires a clean checkout.", launchFailed: true);
        }
        catch (IOException ex)
        {
            return Refuse(AgyReadOnlyCheckout.CheckUnavailable, ex.Message, launchFailed: true);
        }

        bool unchanged;
        (ProcessResult Result, bool TimedOut, bool LaunchFailed) result;
        try { result = await RunTurnAsync(); }
        finally
        {
            try { unchanged = await checkout.VerifyAndRestoreAsync(); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                append("system", $"[runner] {AgyReadOnlyCheckout.Violation}: checkout cleanup failed: {ex.Message}");
                unchanged = false;
            }
        }
        return unchanged ? result : Refuse(AgyReadOnlyCheckout.Violation, "The agent changed the read-only checkout.", launchFailed: false);

        async Task<(ProcessResult Result, bool TimedOut, bool LaunchFailed)> RunTurnAsync()
        {
            if (spec.ProviderFederation is null && cliType == CliSelection.ClaudeCli
                && (unattendedCoding || CliContextModes.Normalize(spec.ContextMode) == CliContextModes.Clean)
                && ProviderCredentialMonitor.Inspect("claude", cleanContextUserHome).SignInKind
                    == ProviderCredentialMonitor.InteractiveClaudeFile)
            {
                append("system", ProviderAccessClassifier.InteractiveClaudeUnsupported);
                return (new ProcessResult(1, "", ProviderAccessClassifier.InteractiveClaudeUnsupported), false, false);
            }

            // A provider probe supplies its own context. Production coding and review
            // workers acquire a sign-in before creating or reopening task state.
            var pool = processAdmission ?? ProviderProcessAdmission.ForHost(cleanContextUserHome,
                message => append("system", $"[runner] {message}"));
            DateTime? waitingSince = null;
            void Waiting(string reason)
            {
                append("system", $"[runner] capacity wait: {reason}");
                waitingSince ??= pool.UtcNow;
                if (unattendedCoding)
                    ProviderAdmissionState.Write(workerDirectory, new(new RunCapacityWaitDto(reason, waitingSince.Value)));
            }
            using var step = cliType == CliSelection.CodexCli && spec.ProviderFederation is null
                ? reviewActivity?.Enter() : null;
            ProviderProcessLease? acquired;
            try
            {
                acquired = (optionsCustomizer is null || processAdmission is not null) && borrowedCleanContext is null
                    && spec.ProviderFederation is null && spec.RunId != ProviderAuthProbe.CleanContextIdentity
                    ? await pool.AcquireAsync(cliType, heavy: true,
                        Waiting, stopToken, maximumWait: spec.SignInWaitLimitSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
                        reviewAspect: reviewActivity is not null)
                    : null;
            }
            catch (ProviderProcessWaitExpiredException ex)
            {
                append("system", $"[runner] {RunCapacityWaitReasons.Expired}: {ex.Message}");
                return (new ProcessResult(125, "", ex.Message) { RunnerFailureReason = RunCapacityWaitReasons.Expired }, false, true);
            }
            // Hold the same entry across both launches even if another entry becomes idle.
            using var admission = acquired;
            if (admission is not null) step?.Admitted();
            if (unattendedCoding) ProviderAdmissionState.Write(workerDirectory, new(Wait: null));
            var retry = false;
            var attempt = await StartAsync(() => retry = true);
            if (!retry || stopToken.IsCancellationRequested) return attempt;
            return await StartAsync(null);

            Task<(ProcessResult Result, bool TimedOut, bool LaunchFailed)> StartAsync(Action? retryOnRefresh)
                => RunCoreAsync(cliType, spec, workerDirectory, append, admission, retryOnRefresh,
                    optionsCustomizer, cleanContextRoot, extraCliArguments, stopToken, unattendedCoding,
                    cleanContextUserHome, onContextFallback, prepareLinuxProcess, onLinuxProcessStarted,
                    stopLinuxProcess, borrowedCleanContext, statusGuard);
        }

        (ProcessResult Result, bool TimedOut, bool LaunchFailed) Refuse(string reason, string detail, bool launchFailed)
        {
            var message = $"{reason}: {detail}";
            append("system", $"[runner] {message}");
            return (new ProcessResult(125, "", message) { RunnerFailureReason = reason }, false, launchFailed);
        }
    }

    internal static async Task<ProcessResult> RunAgySandboxProbeAsync(
        string executable, string prompt, string scratch, CancellationToken ct)
    {
        // This fixed diagnostic is the only workspace-write turn that runs
        // before sandbox proof. It starts in an empty host-owned directory.
        var worker = Directory.CreateDirectory(Path.Combine(scratch, "worker")).FullName;
        var checkout = Directory.CreateDirectory(Path.Combine(scratch, "workspace")).FullName;
        var result = await RunCoreAsync(
            CliSelection.GeminiCli, new DetachedJobSpec(executable, [], checkout, prompt, worker, 30, CliSelection.GeminiCli,
                PermissionMode: CliPermissionModes.WorkspaceWrite, ContextMode: CliContextModes.Shared),
            worker, (_, _) => { }, null, null, stopToken: ct);
        return result.Result;
    }

    private static async Task<(ProcessResult Result, bool TimedOut, bool LaunchFailed)> RunCoreAsync(
        string cliType,
        DetachedJobSpec spec,
        string workerDirectory,
        Action<string, string> append,
        ProviderProcessLease? admission,
        Action? retryOnRefresh,
        Func<CliOptions, CliOptions>? optionsCustomizer = null,
        string? cleanContextRoot = null,
        IReadOnlyList<string>? extraCliArguments = null,
        CancellationToken stopToken = default,
        bool unattendedCoding = false,
        string? cleanContextUserHome = null,
        Action<MechanicalContextFallback>? onContextFallback = null,
        Action<ProcessStartInfo>? prepareLinuxProcess = null,
        Action? onLinuxProcessStarted = null,
        Action<RunStopReason>? stopLinuxProcess = null,
        TaskCleanContextLease? borrowedCleanContext = null,
        StatusCommandGuard? statusGuard = null)
    {
        var sourceHome = cliType == CliSelection.CodexCli ? admission?.SourceHome : null;
        var runId = string.IsNullOrWhiteSpace(spec.RunId)
            ? Path.GetFileName(Path.TrimEndingDirectorySeparator(workerDirectory))
            : spec.RunId!;
        using var trace = CarEventTrace.Open(workerDirectory);
        using var logger = new CarWorkerLogger(Path.Combine(workerDirectory, "car.log"), append);
        var protocolNovelty = new CliProtocolNoveltyTracker(cliType);
        var capture = cliType == CliSelection.CodexCli && spec.ModelCallCapture is { } registration
            ? new CodexSessionCapture(registration, message => append("system", message)) : null;
        using var invocation = spec.ModelCallCapture is { ReviewStepId: null } authority &&
            cliType == CliSelection.ClaudeCli
            ? CaptureSession(authority, spec, cliType, message => append("system", message)) : null;
        string? captureResume = null;
        using var signalRecorder = OperatingSystem.IsLinux()
            ? new SignalRecordingCliSpawner(extraCliArguments, prepareLinuxProcess, onLinuxProcessStarted, stopLinuxProcess)
            : null;
        var options = BuildCliOptions(spec, cliType) with { Spawner = signalRecorder };
        if (optionsCustomizer is not null) options = optionsCustomizer(options);
        var recordsSignals = ReferenceEquals(options.Spawner, signalRecorder);
        options = options with
        {
            Spawner = new CodingWorkerSpawner(cliType, options.Spawner,
                optionsCustomizer is null ? null : options.EnvironmentOverrides, unattendedCoding,
                spec.CodexImageEnabled, spec.CodexWebEnabled, statusGuard,
                capture is null ? null : start => capture.Register(
                    start.FileName, start.WorkingDirectory, start.Environment, captureResume), spec.ProviderFederation, spec.CompilationId,
                codexCleanContext: CliContextModes.Normalize(spec.ContextMode) == CliContextModes.Clean,
                webAccess: spec.WebAccess, resultsDirectory: spec.ResultsDirectory),
        };
        if (spec.WebAccess is not null) append("system", $"[runner] web access: {spec.WebAccess}");
        var runner = new CliRunner(options, logger, new WorkerRunLogPathProvider(workerDirectory));
        var driver = runner.Get(cliType == CliSelection.GeminiCli ? "agy" : cliType);

        CliCleanContextLease? review = null;
        try
        {
            if (sourceHome is not null && !unattendedCoding)
            {
                review = driver.AcquireCleanContext(sourceHome);
                TaskCleanContextStore.BindCodexCredential(sourceHome, review.TempHome);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            review?.Dispose();
            const string reason = "Cannot create the Codex review auth.json symbolic link.";
            append("system", $"[runner] {reason}");
            return (new ProcessResult(125, "", reason), false, true);
        }
        using var processContext = review;
        var cleanContext = borrowedCleanContext;
        if (cliType != CliSelection.GeminiCli && spec.ProviderFederation is null && cleanContext is null
            && processContext is null
            && (sourceHome is not null || CliContextModes.Normalize(spec.ContextMode) == CliContextModes.Clean))
        {
            try
            {
                cleanContext = TaskCleanContextStore.Acquire(
                    cliType,
                    string.IsNullOrWhiteSpace(spec.CleanContextKey) ? runId : spec.CleanContextKey!,
                    userHome: cleanContextUserHome, rootOverride: cleanContextRoot, runnerManaged: true, sourceHome: sourceHome);
                append(
                    "system",
                    $"[runner] clean-context {(cleanContext.Reused ? "reused" : "seeded")} " +
                    $"task home '{cleanContext.HomePath}'");
            }
            catch (Exception ex)
            {
                append("system", $"[runner] stable clean-context acquisition failed: {ex.Message}");
                return (new ProcessResult(125, string.Empty, ex.Message), false, true);
            }
        }

        if (spec.RequireSessionResume
            && (string.IsNullOrWhiteSpace(spec.ResumeSessionId) || cleanContext is { Reused: false }))
        {
            if (borrowedCleanContext is null) cleanContext?.Dispose();
            const string reason = "The Developer skill extension requires the original CLI session.";
            append("system", reason);
            return (new ProcessResult(125, string.Empty, reason), false, true);
        }

        if (spec.ResumeSessionId is not null && (spec.MechanicalResume is not null || spec.TokenCeiling is not null))
        {
            // The sweep may have won before Acquire. Check the session under the
            // worker's lease, which now protects the home through provider exit.
            if (cleanContext is { Reused: true }
                && MechanicalSessionContinuation.SessionExists(cleanContext.HomePath, spec.ResumeSessionId))
            {
                if (spec.MechanicalResume is { } resume)
                    spec = spec with { Prompt = resume.Prompt, TimeoutSeconds = resume.TimeoutSeconds };
            }
            else if (spec.MechanicalResume is not null)
            {
                spec = spec with { ResumeSessionId = null, TokenCeiling = null, TokenBaseline = null };
                onContextFallback?.Invoke(MechanicalContextFallback.FreshSession);
                append("system", $"[runner] mechanical-continuation decision=fresh-run reason={MechanicalSessionContinuation.SessionLostBeforeLaunch}");
            }
            else
            {
                // A spec from before the full prompt was persisted must ask the
                // Task Server to issue a fresh claim with that prompt.
                onContextFallback?.Invoke(MechanicalContextFallback.RequiresFreshClaim);
                if (borrowedCleanContext is null) cleanContext?.Dispose();
                return (new ProcessResult(125, string.Empty, "The planned mechanical session is unavailable."), false, true);
            }
        }

        // Same tail budgets as the legacy engine: the terminal sentinel and the
        // final reply arrive last, so a bounded tail keeps classification intact
        // while a runaway run cannot grow the worker heap without bound.
        var stdout = new BoundedOutputBuffer(2 * 1024 * 1024);
        var stderr = new BoundedOutputBuffer(256 * 1024);
        var finished = new TaskCompletionSource<CliRunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var processStarted = 0;
        long observedTokens = 0;
        long cumulativeBaseline = spec.TokenBaseline ?? -1;
        var tokenCeilingHit = 0;

        void OnOutput(string id, CarOutputLine line)
        {
            if (!string.Equals(id, runId, StringComparison.Ordinal)) return;
            if (line.Stream == "stdout")
            {
                stdout.Append(line.Text);
                capture?.ObserveOutput(line.Text);
                invocation?.Observe(line.Text);
            }
            else if (line.Stream == "stderr") stderr.Append(line.Text);
            append(line.Stream, line.Text);
            if (line.Stream == "stdout" && spec.TokenCeiling is { } ceiling
                && MechanicalTokenUsage.TryRead(line.Text, out var tokens, out var cumulative))
            {
                long total;
                if (cumulative)
                {
                    Interlocked.CompareExchange(ref cumulativeBaseline, tokens, -1);
                    total = Math.Max(Interlocked.Read(ref observedTokens),
                        tokens - Interlocked.Read(ref cumulativeBaseline));
                    Interlocked.Exchange(ref observedTokens, total);
                }
                else total = Interlocked.Add(ref observedTokens, tokens);
                if (total >= ceiling && Interlocked.Exchange(ref tokenCeilingHit, 1) == 0)
                {
                    append("system", $"[runner] resumed mechanical round reached token ceiling {ceiling}; stopping CLI");
                    driver.Stop(runId, RunStopReason.Watchdog);
                }
            }
            if (line.Stream == "stdout"
                && protocolNovelty.TryObserveFrame(line.Text, out var novelty))
                append("system", novelty.ToMarker());
        }

        void OnRunEvent(string id, CliRunEvent evt)
        {
            if (!string.Equals(id, runId, StringComparison.Ordinal)) return;
            if (cliType == CliSelection.CodexCli)
                evt = RunnerCodexEventAdapter.MapKnownError(evt);
            if (evt is CliRunEvent.RunStarted)
            {
                Volatile.Write(ref processStarted, 1);
                invocation?.Started();
            }
            trace.Write(evt);
        }

        void OnFinished(string id, CliRunInfo info)
        {
            if (string.Equals(id, runId, StringComparison.Ordinal)) finished.TrySetResult(info);
        }

        using var captureStop = new CancellationTokenSource();
        var captureTask = capture?.MonitorAsync(captureStop.Token) ?? Task.CompletedTask;
        var captureInterrupted = true;
        driver.OnOutput += OnOutput;
        driver.OnRunEvent += OnRunEvent;
        driver.OnFinished += OnFinished;
        try
        {
            var extraEnvironment = new Dictionary<string, string>
            {
                ["JOB_RESULTS_DIR"] = spec.ResultsDirectory,
            };
            if (cleanContext is not null)
            {
                foreach (var pair in cleanContext.Environment)
                    extraEnvironment[pair.Key] = pair.Value;
            }
            // The agent's own build/test/lint must resolve against the caches
            // repository preparation restored into for this run (TE-52).
            PreparationCacheEnvironment.Apply(extraEnvironment, spec.Environment?
                .Where(pair => WorkerEdgeCredentialBoundary.IsCodingRuntimeName(pair.Key, cliType))
                .ToDictionary(pair => pair.Key, pair => pair.Value));
            ApplyThinkingEnvironment(extraEnvironment, cliType, spec.Model, spec.ThinkingLevel);
            WorkerEdgeCredentialBoundary.RemoveFrom(extraEnvironment);
            // The candidate token must win over the clean home's inherited environment.
            // Only this sign-in's async flow sees it; other CAR children keep the accepted token.
            if (spec.ProviderFederation is null
                && ProviderAuthEnvironment.TryGetForCli(cliType, out var authName, out var authValue))
                extraEnvironment[authName] = authValue;

            var request = new CliRunRequest
            {
                RunId = runId,
                Prompt = spec.Prompt,
                WorkingDirectory = RunWebAccess.WorkingDirectory(
                    spec.WebAccess, cliType, spec.WorkingDirectory, spec.ResultsDirectory),
                Model = spec.Model,
                ThinkingLevel = spec.ThinkingLevel,
                ResumeSessionId = cleanContext is { Reused: false } ? null : spec.ResumeSessionId,
                // Null normalizes to YOLO — documented T1 behaviour jump: remote
                // runs used to inject no flag and let the host config decide.
                PermissionMode = spec.WebAccess == RunWebAccess.ReadOnly ? CliPermissionModes.ReadOnly : spec.PermissionMode,
                // Null normalizes to clean — the second documented jump; safe
                // since CAR-B links the credential seed instead of copying it.
                // The host owns a task-stable lease and injects its home. CAR
                // must not cut a second process-scoped temp home around it.
                CleanContextLease = processContext,
                ContextMode = cliType != CliSelection.GeminiCli && cleanContext is null && spec.ProviderFederation is null && processContext is null
                    ? CliContextModes.Normalize(spec.ContextMode)
                    : CliContextModes.Shared,
                ExtraEnvironment = extraEnvironment,
            };

            captureResume = request.ResumeSessionId;
            var credential = admission?.CaptureCodexCredential();
            var (run, error) = await driver.StartAsync(request, stopToken);
            if (run is null)
            {
                if (borrowedCleanContext is null && cleanContext is { Reused: false })
                {
                    try { cleanContext.Delete(); }
                    catch (Exception ex)
                    {
                        append("system", $"[runner] failed-start clean-context cleanup failed: {ex.Message}");
                    }
                }
                append("system", $"[runner] car engine failed to start {cliType}: {error}");
                return (new ProcessResult(125, string.Empty, error ?? "CAR start failed"), false, true);
            }

            var timedOut = false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            Task deadline;
            if (spec.ResumeSessionId is not null && spec.TokenCeiling is not null)
                deadline = MechanicalRoundDeadline.WaitAsync(spec.TimeoutSeconds, workerDirectory, append, timeout.Token);
            else
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(spec.TimeoutSeconds));
                deadline = Task.Delay(Timeout.InfiniteTimeSpan, timeout.Token);
            }
            var completed = await Task.WhenAny(finished.Task, deadline);
            timeout.Cancel();
            try { await deadline; }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            if (!ReferenceEquals(completed, finished.Task))
            {
                timedOut = true;
                append("system", stopToken.IsCancellationRequested
                    ? "[runner] caller deadline expired; stopping CLI"
                    : $"[runner] run exceeded {spec.TimeoutSeconds}s timeout");
                driver.Stop(runId, RunStopReason.Watchdog);
                await Task.WhenAny(finished.Task, Task.Delay(StopGrace));
            }

            if (timedOut)
            {
                invocation?.Finish(stopToken.IsCancellationRequested ? "cancelled" : "failed");
                // Byte parity with the legacy timeout result: classification input
                // stays "Runner timeout" / exit 124, not a partial transcript.
                return (new ProcessResult(124, string.Empty,
                    Volatile.Read(ref tokenCeilingHit) != 0
                        ? "Resumed mechanical token ceiling reached" : "Runner timeout"), true, false);
            }

            var info = await finished.Task;
            var exitCode = info.ExitCode ?? 125;
            var tokenLimit = Volatile.Read(ref tokenCeilingHit) != 0;
            invocation?.Finish(exitCode == 0 && !tokenLimit ? "completed" : "failed");
            if (tokenLimit)
                return (new ProcessResult(124, stdout.ToString(), "Resumed mechanical token ceiling reached"), true, false);
            captureInterrupted = exitCode != 0;
            var output = stdout.ToString();
            var errors = stderr.ToString();
            if (credential?.ShouldRetry(exitCode, output, errors,
                    retryOnRefresh is not null && !stopToken.IsCancellationRequested,
                    message => append("system", message)) == true)
                retryOnRefresh?.Invoke();
            return (
                new ProcessResult(
                    exitCode,
                    output,
                    errors,
                    recordsSignals ? signalRecorder?.ReadRecordedSignal(exitCode) : null),
                false,
                LaunchFailed: Volatile.Read(ref processStarted) == 0 || info.ProcessId <= 0);
        }
        finally
        {
            driver.OnOutput -= OnOutput;
            driver.OnRunEvent -= OnRunEvent;
            driver.OnFinished -= OnFinished;
            try { driver.Forget(runId); }
            finally
            {
                await captureStop.CancelAsync();
                await captureTask;
                capture?.Finish(captureInterrupted);
                try { if (borrowedCleanContext is null) cleanContext?.Dispose(); }
                catch (Exception ex)
                {
                    append("system", $"[runner] clean-context last-use update failed: {ex.Message}");
                }
            }
        }
    }

    // Preserve the current Claude models' ladders across CAR versions. Use Claude Code's native
    // effort override so worker and read-only turns retain an explicit card level.
    internal static void ApplyThinkingEnvironment(
        Dictionary<string, string> environment, string cli, string? model, string? thinking)
    {
        if (cli != CliSelection.ClaudeCli || model is null
            || (ClaudeCliRelease.MinimumVersionForModel(model) is null
                && !ExecutionModelIdentity.Equivalent(model, "claude-fable-5-2"))) return;
        var level = thinking?.Trim().ToLowerInvariant();
        if (level is "low" or "medium" or "high" or "xhigh" or "max")
            environment["CLAUDE_CODE_EFFORT_LEVEL"] = level;
    }

    /// <summary>The production CAR options for one worker spec.</summary>
    private static CliOptions BuildCliOptions(DetachedJobSpec spec, string cliType) => new()
    {
        ClaudePath = cliType == CliSelection.ClaudeCli ? spec.FileName : null,
        CodexPath = cliType == CliSelection.CodexCli ? spec.FileName : null,
        AgyPath = cliType == CliSelection.GeminiCli ? spec.FileName : null,
        // CAR-A: keep the remote prompt transport exactly what it always was —
        // stdin — instead of inheriting the library's argv default.
        ClaudePromptTransport = ClaudePromptTransport.Stdin,
        // Remote agents author their own commits; the host owns push, salvage and
        // the verified delivery. Turning CAR's git guard on here would block the
        // established remote contribution model — that decision belongs to a
        // later tranche, not to a transport migration.
        AllowAgentGitMutation = true,
        // A runner-materialized subagent set plus a prompt block would be a third,
        // undecided behaviour change; T1 ships exactly two.
        Delegation = new DelegationOptions { Enabled = false },
    };

    /// <summary>
    /// CAR's own per-stream run log, kept inside the worker directory next to
    /// <c>output.jsonl</c> so nothing accumulates outside the slot that
    /// teardown already deletes (CAR-D later removes the double write).
    /// </summary>
    private sealed class WorkerRunLogPathProvider(string workerDirectory) : IRunLogPathProvider
    {
        public string GetRunLogDirectory(string runId) => Path.Combine(workerDirectory, "car-log");
        public string GetActiveJobsFile() => Path.Combine(workerDirectory, "car-active-runs.json");
    }

    /// <summary>
    /// Library diagnostics: everything to <c>car.log</c> in the worker directory,
    /// warnings and errors additionally as <c>system</c> lines into the shipped
    /// output log so an operator sees anomalies without shelling into the host.
    /// </summary>
    private sealed class CarWorkerLogger : ILogger, IDisposable
    {
        private readonly StreamWriter _file;
        private readonly Action<string, string> _append;
        private readonly object _gate = new();

        public CarWorkerLogger(string path, Action<string, string> append)
        {
            _file = new StreamWriter(new FileStream(
                path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            { AutoFlush = true };
            _append = append;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var text = formatter(state, exception) + (exception is null ? "" : $" :: {exception.Message}");
            lock (_gate) _file.WriteLine($"{DateTime.UtcNow:O} [{logLevel}] {text}");
            if (logLevel >= LogLevel.Warning) _append("system", $"[car] {text}");
        }

        public void Dispose() => _file.Dispose();
    }
    /// <summary>
    /// CAR inherits the daemon environment even when its request overlay is clean.
    /// Enforce the same policy as the detached worker at the final process boundary.
    /// Explicit fixture overrides from the trusted test-only options customizer
    /// remain available to replay binaries. Production requests cannot supply them.
    /// </summary>
    internal sealed class CodingWorkerSpawner(
        string cliType,
        ICliProcessSpawner? inner = null,
        IReadOnlyDictionary<string, string>? testEnvironmentOverrides = null,
        bool unattendedCoding = false,
        bool codexImageEnabled = false,
        bool codexWebEnabled = false,
        StatusCommandGuard? statusGuard = null,
        Action<ProcessStartInfo>? beforeSpawn = null,
        FederatedProviderLaunch? providerFederation = null, string? compilationId = null,
        bool codexCleanContext = false,
        string? webAccess = null, string? resultsDirectory = null) : ICliProcessSpawner
    {
        internal static readonly IReadOnlyList<string> CodexCleanContextOverrides =
            ["features.plugins=false", "features.apps=false"];

        public CliSpawn Spawn(ProcessStartInfo startInfo)
        {
            // Codex accepts global config overrides before exec, including exec resume.
            var nextOverride = 0;
            void Override(string setting)
            {
                startInfo.ArgumentList.Insert(nextOverride++, "-c");
                startInfo.ArgumentList.Insert(nextOverride++, setting);
            }
            if (unattendedCoding && cliType == CliSelection.CodexCli)
            {
                Override($"developer_instructions=\"{CodexUnattendedInstructions}\"");
                Override("background_terminal_max_timeout=300000");
                // codex-cli 0.174 stopped forcing `never` in exec and 0.176 routes
                // approvals to a human by default; nobody answers an unattended run.
                Override("approval_policy=\"never\"");
                // These gates apply before Codex builds the Code Mode host schema.
                if (!codexImageEnabled) Override("features.image_generation=false");
                if (!codexWebEnabled) Override("web_search=\"disabled\"");
            }
            if (codexCleanContext && cliType == CliSelection.CodexCli)
            {
                // Each clean home would otherwise download its own plugin catalog
                // and apps tool cache, about 250 MB per task home (AGT-5327).
                foreach (var setting in CodexCleanContextOverrides) Override(setting);
            }
            WorkerEdgeCredentialBoundary.ApplyCodingEnvironment(startInfo.Environment, cliType, unattendedCoding,
                federated: providerFederation is not null, compilationId: compilationId);
            statusGuard?.AddHookArguments(startInfo.ArgumentList, cliType);
            if (testEnvironmentOverrides is not null)
                foreach (var pair in testEnvironmentOverrides) startInfo.Environment[pair.Key] = pair.Value;
            if (providerFederation is not null)
                ProviderAuthEnvironment.ConfigureFederation(startInfo.Environment, startInfo.ArgumentList, providerFederation);
            if (cliType == CliSelection.GeminiCli)
                startInfo.Environment[AgySandboxProbe.DisableAutoUpdate] = "true";
            // Last, so the check covers every argument added above.
            if (webAccess is not null)
                RunWebAccess.Narrow(webAccess, cliType, startInfo.ArgumentList, resultsDirectory!, startInfo.WorkingDirectory);
            beforeSpawn?.Invoke(startInfo);
            if (inner is not null) return inner.Spawn(startInfo);
            if (OperatingSystem.IsWindows())
            {
                // Retain CAR's curated Windows handle inheritance as well as its pipes.
                return SpawnWindows(startInfo);
            }
            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.Start();
            return new CliSpawn(process,
                startInfo.RedirectStandardInput ? process.StandardInput.BaseStream : Stream.Null,
                process.StandardOutput, process.StandardError);
        }

        // CAR keeps its native adapter internal. Bind the pinned contract
        // instead of falling back to broader Windows handle inheritance. Missing
        // members fail the launch closed; the regression test checks this shape.
        internal static MethodInfo WindowsSpawnMethod => typeof(CliRunner).Assembly
            .GetType("CodingAgentRunner.Execution.Win.WindowsHandleScrubSpawner", throwOnError: true)!
            .GetMethod("Spawn", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException("CAR Windows spawn contract is unavailable.");

        private static CliSpawn SpawnWindows(ProcessStartInfo startInfo)
        {
            var method = WindowsSpawnMethod;
            var result = method.Invoke(null,
            [
                startInfo.FileName, startInfo.ArgumentList.ToArray(), startInfo.WorkingDirectory,
                startInfo.Environment.Where(pair => pair.Value is not null)
                    .ToDictionary(pair => pair.Key, pair => pair.Value!),
                startInfo.RedirectStandardInput, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, null,
            ]) ?? throw new InvalidOperationException("CAR Windows spawn returned no process.");
            object? Read(string name) => method.ReturnType.GetProperty(name)!.GetValue(result);
            return new CliSpawn((Process)Read("Process")!, (Stream?)Read("Stdin") ?? Stream.Null,
                new StreamReader((Stream)Read("Stdout")!), new StreamReader((Stream)Read("Stderr")!),
                _ => ((Action)Read("KillTree")!)());
        }

    }
}

/// <summary>
/// The typed event trace (<c>events.jsonl</c> in the worker directory). It
/// records the live <see cref="CliRunEvent"/> stream emitted by CAR.
/// </summary>
internal sealed class CarEventTrace : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly StreamWriter _writer;
    private readonly object _gate = new();
    private long _sequence;

    private CarEventTrace(StreamWriter writer) => _writer = writer;

    public static CarEventTrace Open(string workerDirectory)
        => new(new StreamWriter(new FileStream(
                Path.Combine(workerDirectory, "events.jsonl"),
                FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            { AutoFlush = true });

    public void Write(CliRunEvent evt)
    {
        try
        {
            var entry = new
            {
                Sequence = Interlocked.Increment(ref _sequence),
                Timestamp = DateTime.UtcNow,
                Type = evt.GetType().Name,
                Event = (object)evt,
            };
            var line = JsonSerializer.Serialize(entry, Json);
            lock (_gate) _writer.WriteLine(line);
        }
        catch
        {
            // The trace is observability, never a run failure.
        }
    }

    public void Dispose() => _writer.Dispose();
}
