using AgentStudio.CliHosting;
using System.Diagnostics;
using AgentStudio.TaskServer.Contracts;
using CodingAgentRunner;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Adapters;
using CodingAgentRunner.Delegation;
using CodingAgentRunner.Execution;
using CarRunInfo = CodingAgentRunner.Model.CliRunInfo;
using LibOutcome = CodingAgentRunner.Model.RunOutcome;

namespace AgentStudio.Cli;

/// <summary>
/// CAR-backed half of <see cref="GenericCliExecutionService"/>. CAR owns CLI
/// descriptors, argv, hardening, process lifecycle and typed events. This host
/// bridge keeps Studio's durable output mirror, UI rendering, usage/session
/// capture, active-job reaper and terminal sentinel classification.
/// </summary>
public partial class GenericCliExecutionService
{
    /// <summary>
    /// Test seam used by parity fixtures to replace only the final process
    /// launch. Production leaves it null.
    /// </summary>
    internal Func<CliOptions, CliOptions>? CarOptionsCustomizer { get; set; }

    /// <summary>
    /// Test seam for a failure after the process exists but before CAR can
    /// finish registering the run. Production leaves it null.
    /// </summary>
    internal Action<Process>? CarAfterSpawnForTest { get; set; }

    /// <summary>
    /// Maps Studio's persisted CLI type to the CAR descriptor that launches it.
    /// Studio keeps <c>gemini</c> as Antigravity's persisted identity.
    /// </summary>
    internal static string CarCliTypeFor(string studioCliType) => CliTypes.CarDescriptor(studioCliType)!;

    private async Task<(CliExecution? Execution, string? Error)> StartCarAsync(
        string jobId,
        string jobKey,
        string prompt,
        string workingDirectory,
        string? sessionName,
        bool resumeSession,
        string? model,
        string? thinkingLevel,
        string? jobFolderPath,
        string? permissionMode,
        string? contextMode,
        IReadOnlyDictionary<string, string>? environment,
        string? webAccess,
        CancellationToken ct)
    {
        // AGT-5655: a research run with web access writes only its results folder.
        var resultsDirectory = string.IsNullOrWhiteSpace(jobFolderPath) ? null : Path.Combine(jobFolderPath, "results");
        if (webAccess == RunWebAccess.ReadOnly)
        {
            if (resultsDirectory is null)
                return (null, "A research run with web access needs a job folder for its results.");
            Directory.CreateDirectory(resultsDirectory);
            permissionMode = CliPermissionModes.ReadOnly;
        }
        var carCliType = CarCliTypeFor(CliType);
        var agyPath = carCliType == CliTypes.Agy ? GetCliPath() : null;
        if (agyPath is not null && BuiltInCliBehaviors.IsRetiredGoogleCliPath(agyPath))
            return (null, BuiltInCliBehaviors.AgyNotFound);

        ProcInfo? previousExited = null;
        if (_processes.TryGetValue(jobKey, out var existing))
        {
            if (existing.Execution.Status == RunStatuses.Running && !existing.Process.HasExited)
                return (null, $"{CliType} CLI process already running for job '{jobId}'");
            // Keep the retained attempt in place until the replacement has
            // been adopted. If startup fails, its identity-guarded retention
            // timer still owns the task-stable clean-context home.
            previousExited = existing;
        }

        // Studio still owns model qualification against its live catalog. CAR
        // then performs the common trim/thinking normalization when it builds
        // the descriptor launch.
        var invocationModel = NormalizeModelForInvocation(model);
        var invocationThinkingLevel = ModelMetadataRegistry.ResolveThinkingLevel(
            CliType, invocationModel, thinkingLevel);
        var usesStudioThinkingCompatibility = RequiresStudioThinkingCompatibility(
            CliType, invocationModel, invocationThinkingLevel);

        // Studio's shared host library owns the longer task boundary so Codex
        // rollouts remain resumable across attempts and backend restarts. Hand
        // that home to CAR as shared + explicit env so CAR does not create a
        // second process-scoped home.
        CleanContextPreparation? cleanContext = null;
        var cleanContextReused = false;
        if (CliContextModes.Normalize(contextMode) == CliContextModes.Clean && SupportsCleanContext)
        {
            (cleanContext, cleanContextReused) = AcquireCleanContext(jobKey, workingDirectory);
            if (cleanContext != null)
            {
                _logger.LogInformation(
                    "{Cli} CAR run for job {JobId}: {Mode} task-scoped clean home at {Home}",
                    CliType,
                    jobId,
                    cleanContextReused ? "reusing" : "seeded",
                    cleanContext.TempHome);
            }
        }

        var extraEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (resultsDirectory is not null)
            extraEnvironment["JOB_RESULTS_DIR"] = resultsDirectory;
        if (cleanContext != null)
            foreach (var pair in cleanContext.EnvOverrides)
                extraEnvironment[pair.Key] = pair.Value;
        // Repository preparation restored this run's dependencies into per-run
        // cache folders; the agent's build, test and lint commands must resolve
        // against the same folders (TE-52).
        PreparationCacheEnvironment.Apply(extraEnvironment, environment);

        // Codex has no system-prompt-file flag. Preserve the Studio-owned
        // completion/sandbox instructions in the stdin prompt while CAR owns
        // the descriptor argv and prompt transport.
        var effectivePrompt = string.Equals(CliType, CliTypes.Codex, StringComparison.OrdinalIgnoreCase)
                              && !string.IsNullOrEmpty(prompt)
            ? BuiltInCliBehaviors.BuildSystemPromptPrefix(OperatingSystem.IsWindows()) + prompt
            : prompt;

        // A post-run handler can start another turn under the same job key
        // before this turn has acknowledged delivery.
        var turnId = Guid.NewGuid().ToString("N");
        var carLogPaths = new StudioCarLogPathProvider(this, turnId);
        var rulesPath = string.Equals(CliType, CliTypes.Claude, StringComparison.OrdinalIgnoreCase)
            ? BuiltInCliBehaviors.ResolveAgentRulesPath(this)
            : null;

        var baseOptions = new CliOptions
        {
            ClaudePath = string.Equals(CliType, CliTypes.Claude, StringComparison.OrdinalIgnoreCase)
                ? GetCliPath()
                : null,
            CodexPath = string.Equals(CliType, CliTypes.Codex, StringComparison.OrdinalIgnoreCase)
                ? GetCliPath()
                : null,
            AgyPath = agyPath,
            // CAR-A: keep large prompts out of argv and process listings. CAR
            // writes the complete one-shot prompt, flushes it, and closes stdin
            // before the model turn starts.
            ClaudePromptTransport = ClaudePromptTransport.Stdin,
            AllowAgentGitMutation = false,
            Delegation = new DelegationOptions { Enabled = false },
        };
        if (CarOptionsCustomizer != null) baseOptions = CarOptionsCustomizer(baseOptions);

        // CAR 0.7.0 has no descriptor/extra-argv overlay. Its public spawner
        // seam is therefore the narrow interim integration point for Studio's
        // Claude system-prompt file. The wrapper also exposes the exact Process
        // instance for host active-job tracking. PROJ-011/public-cli-launch-overlay
        // and public-hardened-spawner-composition record the missing library APIs.
        TaskProcessReaper? processReaper = null;
        var durableEnabled = _configuration.GetValue("LocalCliDurability:Enabled", true)
                             && baseOptions.Spawner == null
                             && CarAfterSpawnForTest == null;
        var invocationContext = ModelInvocationPublisher.Current;
        var workerEvidence = durableEnabled && invocationContext is not null
            ? ModelCalls?.CreateLocal(CliType, invocationModel, invocationThinkingLevel, invocationContext, effectivePrompt)
            : null;
        var liveEvidence = !durableEnabled && invocationContext is not null
            ? ModelCalls?.Start(CliType, invocationModel, invocationThinkingLevel, invocationContext, effectivePrompt, CliType == CliTypes.Codex ? "turn" : "session")
            : null;
        DurableLocalCliProcessSpawner? durableSpawner = null;
        if (durableEnabled)
        {
            durableSpawner = new DurableLocalCliProcessSpawner(
                GetDurableWorkerDirectory(jobKey, turnId), invocation: workerEvidence, provider: CliType,
                taskCodexHome: CliType == CliTypes.Codex ? cleanContext?.TempHome : null);
        }
        var processSpawner = new DecoratingCliProcessSpawner(
            startInfo =>
            {
                AddClaudeRulesArgument(startInfo, rulesPath);
                if (usesStudioThinkingCompatibility)
                    AddClaudeThinkingArgument(startInfo, invocationThinkingLevel);
                // The task attachments are in the job folder, next to the results.
                if (webAccess is not null)
                    RunWebAccess.Narrow(webAccess, CliType, startInfo.ArgumentList, resultsDirectory ?? string.Empty,
                        startInfo.WorkingDirectory, jobFolderPath is null ? [] : [jobFolderPath]);
                TaskProcessReaper.WrapStartInfoForProcessGroup(startInfo);
            },
            durableSpawner ?? baseOptions.Spawner,
            process =>
            {
                // A durable worker must remain outside the host-owned
                // process group. Its own worker process owns the CLI subtree
                // across backend restarts. Non-durable launches remain owned
                // directly by the backend's cross-platform reaper.
                if (durableSpawner == null)
                {
                    try { processReaper = TaskProcessReaper.CreateForProcess(process, _logger); }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not attach the task process reaper to CAR PID {Pid}", process.Id);
                    }
                }
                liveEvidence?.Started();
                CarAfterSpawnForTest?.Invoke(process);
            },
            networked: !SecurityProfiles.IsLocal(_configuration),
            admit: durableSpawner is null && CarOptionsCustomizer is null && CarAfterSpawnForTest is null ? startInfo =>
            {
                var admission = ProviderProcessAdmission.ForHost(log: message => _logger.LogInformation("{Message}", message));
                if (CliType == CliTypes.Codex) admission.MigrateLegacyCodexHome();
                var lease = admission.AcquireAsync(CliType, heavy: true,
                    reason => _logger.LogInformation("CLI capacity wait: {Reason}", reason), ct).GetAwaiter().GetResult();
                try
                {
                    if (CliType == CliTypes.Codex && lease.SourceHome is { } sourceHome)
                    {
                        if (cleanContext is not null)
                        {
                            TaskCleanContextStore.BindCodexCredential(sourceHome, cleanContext.TempHome);
                            startInfo.Environment["CODEX_HOME"] = cleanContext.TempHome;
                        }
                        else startInfo.Environment["CODEX_HOME"] = sourceHome;
                    }
                    return lease;
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            } : null);
        var options = baseOptions with { Spawner = processSpawner };

        var runner = new CliRunner(options, _logger, carLogPaths);
        var driver = runner.Get(carCliType);
        var bridge = new CarCallbackBridge(this, driver, jobKey, liveEvidence);
        bridge.Subscribe();

        var request = new CliRunRequest
        {
            RunId = jobKey,
            Prompt = effectivePrompt,
            WorkingDirectory = RunWebAccess.WorkingDirectory(
                webAccess, CliType, workingDirectory, resultsDirectory ?? string.Empty),
            Model = invocationModel,
            ThinkingLevel = invocationThinkingLevel,
            ResumeSessionId = resumeSession && IsCompatibleSessionName(sessionName)
                ? sessionName
                : null,
            PermissionMode = permissionMode,
            // The task-scoped clean home is already injected above. Asking CAR
            // for another clean home would make resume point at the wrong state.
            ContextMode = CliContextModes.Shared,
            ExtraEnvironment = extraEnvironment,
        };

        CarRunInfo? carRun;
        string? startError;
        try
        {
            (carRun, startError) = await driver.StartAsync(request, ct);
        }
        catch (Exception ex)
        {
            CleanupFailedCarStart(
                jobKey,
                driver,
                bridge,
                processSpawner.SpawnedProcess,
                processReaper,
                cleanContext,
                cleanContextReused,
                carLogPaths);
            durableSpawner?.Worker?.Delete();
            _logger.LogError(ex, "CAR failed to start {Cli} for job {JobId}", CliType, jobId);
            return (null, $"Failed to start {CliType} CLI through CAR: {ex.Message}");
        }

        if (carRun == null)
        {
            CleanupFailedCarStart(
                jobKey,
                driver,
                bridge,
                processSpawner.SpawnedProcess,
                processReaper,
                cleanContext,
                cleanContextReused,
                carLogPaths);
            durableSpawner?.Worker?.Delete();
            return (null, startError ?? $"CAR failed to start {CliType} CLI");
        }

        Process? process = null;
        ProcInfo? adoptedInfo = null;
        try
        {
            process = processSpawner.SpawnedProcess;
            if (process == null)
            {
                process = Process.GetProcessById(carRun.ProcessId);
            }

            var execution = new CliExecution
            {
                JobId = jobId,
                TaskKey = jobKey,
                ProcessId = carRun.ProcessId,
                StartedAt = carRun.StartedAt,
                Status = "running",
                Model = carRun.Model,
                ThinkingLevel = carRun.ThinkingLevel
                                ?? (usesStudioThinkingCompatibility ? invocationThinkingLevel : null),
            };

            var logDir = GetOutputLogDir(jobKey);
            adoptedInfo = new ProcInfo(process, execution, workingDirectory)
            {
                OutputLogPath = logDir,
                OutputLog = new RunLogStore(logDir),
                SessionName = sessionName,
                LastStreamedAt = execution.StartedAt,
                PermissionMode = permissionMode,
                ContextMode = CliContextModes.Normalize(contextMode),
                CleanContext = cleanContext,
                ProcessReaper = processReaper,
                CarDriver = driver,
                DurableWorker = durableSpawner?.Worker,
            };
            var info = adoptedInfo;

            TrackActiveJob(new ActiveJob
            {
                TaskKey = jobKey,
                JobId = jobId,
                ProcessId = process.Id,
                ProcessName = SafeProcessName(process),
                ProcessStartTimeUtc = SafeProcessStartTime(process),
                StartedAt = execution.StartedAt,
                WorkerDirectory = durableSpawner?.Worker?.DirectoryPath,
                CarLogId = turnId,
                WorkingDirectory = workingDirectory,
                JobFolderPath = jobFolderPath,
                Model = execution.Model,
                ThinkingLevel = execution.ThinkingLevel,
                PermissionMode = permissionMode,
                ContextMode = CliContextModes.Normalize(contextMode),
                SessionName = sessionName,
            }, info);
            try { info.OutputLog.Reset(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to reset CLI output log dir {Path}", logDir); }

            try { OnStarted?.Invoke(jobKey, execution); }
            catch (Exception ex) { _logger.LogWarning(ex, "OnStarted subscriber threw for {JobId}", jobId); }

            bridge.PublishRunStarted(info);

            try { StartSessionLiveness(jobKey, info, resumeSession, sessionName); }
            catch (Exception ex) { _logger.LogDebug(ex, "StartSessionLiveness hook threw for {JobId}", jobId); }

            var startedLine = new CliOutputLine
            {
                Timestamp = DateTime.UtcNow,
                Stream = "system",
                Text = BuildStartedLineText(
                    CliType,
                    process.Id,
                    invocationModel,
                    invocationThinkingLevel,
                    sessionName,
                    resumeSession),
            };
            info.OutputBuffer.Add(startedLine);
            if (!info.OutputLog.Append(startedLine)) NotePersistFailure(jobKey, info);
            try { OnOutput?.Invoke(jobKey, startedLine); }
            catch (Exception ex) { _logger.LogWarning(ex, "OnOutput subscriber threw for {JobId}", jobId); }

            _logger.LogInformation(
                "Started {Cli} CLI through CAR for job {JobId} (PID {Pid}) in {Cwd}",
                CliType,
                jobId,
                process.Id,
                workingDirectory);

            bridge.Attach(info, carLogPaths);
            return (info.Execution, null);
        }
        catch (Exception ex)
        {
            if (adoptedInfo != null)
                _processes.TryRemove(new KeyValuePair<string, ProcInfo>(jobKey, adoptedInfo));
            if (previousExited != null)
                _processes.TryAdd(jobKey, previousExited);
            try { if (adoptedInfo != null) RemoveActiveJob(jobKey, adoptedInfo.Execution); }
            catch (Exception removeEx) { _logger.LogDebug(removeEx, "CAR cleanup active-job removal failed for {JobId}", jobId); }
            try { adoptedInfo?.OutputLog.Dispose(); }
            catch (Exception disposeEx) { _logger.LogDebug(disposeEx, "CAR cleanup output-log dispose failed for {JobId}", jobId); }
            CleanupFailedCarStart(
                jobKey,
                driver,
                bridge,
                process,
                processReaper,
                cleanContext,
                cleanContextReused,
                carLogPaths);
            durableSpawner?.Worker?.Delete();
            _logger.LogError(ex, "CAR host failed to adopt {Cli} process for job {JobId}", CliType, jobId);
            return (null, $"CAR started {CliType} but Studio could not adopt the process: {ex.Message}");
        }
    }

    private void CleanupFailedCarStart(
        string jobKey,
        ICliDriver driver,
        CarCallbackBridge bridge,
        Process? spawnedProcess,
        TaskProcessReaper? processReaper,
        CleanContextPreparation? cleanContext,
        bool cleanContextReused,
        StudioCarLogPathProvider carLogPaths)
    {
        bridge.Detach();

        // StartAsync can throw after the spawner has returned but before CAR
        // records the run in its driver table. Stop is still attempted first,
        // but the captured process is the authority on this partial-start path.
        try { driver.Stop(jobKey, RunStopReason.Cancelled); }
        catch (Exception ex) { _logger.LogDebug(ex, "CAR cleanup stop failed for {JobId}", jobKey); }

        try { processReaper?.Terminate(); }
        catch (Exception ex) { _logger.LogDebug(ex, "CAR cleanup process reaper failed for {JobId}", jobKey); }
        try { processReaper?.Dispose(); }
        catch (Exception ex) { _logger.LogDebug(ex, "CAR cleanup process-reaper dispose failed for {JobId}", jobKey); }

        if (spawnedProcess != null)
        {
            try
            {
                if (!spawnedProcess.HasExited)
                    spawnedProcess.Kill(entireProcessTree: true);
                spawnedProcess.WaitForExit(10_000);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Direct CAR process cleanup failed for {JobId}", jobKey);
            }
        }

        try { driver.Forget(jobKey); }
        catch (Exception ex) { _logger.LogDebug(ex, "CAR cleanup forget failed for {JobId}", jobKey); }

        CleanupFreshCleanContext(jobKey, cleanContext, cleanContextReused);
        carLogPaths.DeleteRun(jobKey);
    }

    private void CleanupFreshCleanContext(
        string jobKey,
        CleanContextPreparation? cleanContext,
        bool cleanContextReused)
    {
        if (cleanContext == null || cleanContextReused) return;
        _cleanContextsByJob.TryRemove(
            new KeyValuePair<string, CleanContextPreparation>(jobKey, cleanContext));
        try { cleanContext.Delete(); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed-start clean-context cleanup failed for {JobId}", jobKey);
        }
    }

    private static void AddClaudeRulesArgument(
        ProcessStartInfo startInfo,
        string? rulesPath)
    {
        if (string.IsNullOrWhiteSpace(rulesPath)) return;
        if (startInfo.ArgumentList.Contains("--append-system-prompt-file")) return;
        startInfo.ArgumentList.Add("--append-system-prompt-file");
        startInfo.ArgumentList.Add(rulesPath);
    }

    private static bool RequiresStudioThinkingCompatibility(
        string cliType,
        string? model,
        string? thinkingLevel)
        => string.Equals(cliType, CliTypes.Claude, StringComparison.OrdinalIgnoreCase)
           && !string.IsNullOrWhiteSpace(thinkingLevel)
           && ModelMetadataRegistry.Find(model)?.ThinkingLevels is { Length: > 0 }
           && CliThinkingLevels.For(cliType, model).Count == 0;

    private static void AddClaudeThinkingArgument(
        ProcessStartInfo startInfo,
        string? thinkingLevel)
    {
        if (string.IsNullOrWhiteSpace(thinkingLevel)) return;
        if (startInfo.ArgumentList.Contains("--effort")) return;
        startInfo.ArgumentList.Add("--effort");
        startInfo.ArgumentList.Add(thinkingLevel);
    }

    private void HandleCarOutput(string jobKey, ProcInfo info, CliOutputLine rawLine)
    {
        if (!info.OutputLog.Append(rawLine)) NotePersistFailure(jobKey, info);
        else if (info.PersistFailureCount > 0)
        {
            _logger.LogInformation(
                "CLI output persistence recovered for {JobId} after {Count} dropped line(s)",
                jobKey,
                info.PersistFailureCount);
            info.PersistFailureCount = 0;
        }

        info.LastStreamedAt = DateTime.UtcNow;
        CheckEnvironmentBlocker(jobKey, info, rawLine);
        try { CaptureRawLine(jobKey, rawLine); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CaptureRawLine threw for CAR job {JobId}", jobKey);
        }

        IEnumerable<CliOutputLine> transformed;
        try { transformed = TransformReadLine(rawLine); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TransformReadLine threw for CAR job {JobId}; falling back to raw", jobKey);
            transformed = [rawLine];
        }

        foreach (var outputLine in transformed)
        {
            info.OutputBuffer.Add(outputLine);
            try { OnOutputLine(info, outputLine); }
            catch (Exception ex) { _logger.LogWarning(ex, "OnOutputLine hook threw for CAR job {JobId}", jobKey); }
            try { OnOutput?.Invoke(jobKey, outputLine); }
            catch (Exception ex) { _logger.LogWarning(ex, "OnOutput subscriber threw for CAR job {JobId}", jobKey); }
        }

        // The detached worker has already flushed this raw line to its own
        // append-only log. Persist the consumed sequence after all host-side
        // transforms and subscribers complete so a replacement starts at the
        // first line the old backend did not fully publish.
        try { info.DurableWorker?.AcknowledgeLiveLine(rawLine.Stream, rawLine.Text); }
        catch (Exception ex) { _logger.LogDebug(ex, "Durable output cursor write failed for {JobId}", jobKey); }
    }

    private void CaptureAgySession(ProcInfo info, CliRunEvent evt)
    {
        if (info.CapturedSessionId != null
            || evt is not CliRunEvent.SessionStarted { SessionId: { } sessionId }
            || !IsCompatibleSessionName(sessionId))
            return;

        info.CapturedSessionId = sessionId;
        info.SessionName ??= sessionId;
        _logger.LogInformation("Captured Antigravity session id {Id}", sessionId);
    }

    private void RecoverAgySession(string jobKey, ProcInfo info, string stream, string text)
    {
        if (CliType != CliTypes.Gemini || info.CapturedSessionId != null || stream != "stdout")
            return;

        foreach (var evt in AgyEventAdapter.Map(text, jobKey))
            CaptureAgySession(info, evt);
    }

    private CliRunEvent NormalizeCarEvent(CliRunEvent evt, CliOutputLine? sourceLine = null)
    {
        if (!string.Equals(CliType, CliTypes.Codex, StringComparison.OrdinalIgnoreCase)
            || evt is not CliRunEvent.ToolCompleted completed
            || BuiltInCliBehaviors.TryExtractCommandExecution(sourceLine?.Text)?.ExitCode is not int exitCode
            || exitCode == 0
            || completed.IsError)
        {
            return evt;
        }

        return new CliRunEvent.ToolCompleted(
            completed.ToolName,
            IsError: true,
            completed.FirstLine)
        {
            RunId = evt.RunId,
        };
    }

    private async Task FinishCarRunAsync(
        string jobKey,
        ProcInfo info,
        CarRunInfo carRun,
        ICliDriver driver,
        CarCallbackBridge bridge,
        StudioCarLogPathProvider carLogPaths)
    {
        if (Interlocked.Exchange(ref info.FinalizationStarted, 1) != 0) return;

        var delivered = false;
        try
        {
            try { info.SessionLiveness?.Dispose(); }
            catch (Exception __ex) { SilentCatch.Note(__ex, "BackendCarExecution: liveness dispose"); }
            info.SessionLiveness = null;

            var duration = carRun.DurationSeconds
                           ?? (DateTime.UtcNow - info.Execution.StartedAt).TotalSeconds;
            // The durable worker's own result is the exit-code authority for a
            // local run: CAR observes the worker through a reopened process
            // handle, which cannot report an exit code on Linux, and the
            // recovered-after-restart path already classifies from this file.
            var exitCode = info.DurableWorker?.ReadResult()?.ExitCode ?? carRun.ExitCode;
            if (info.StopReason == RunStopReason.None
                && string.Equals(carRun.Status, "stopped", StringComparison.OrdinalIgnoreCase))
            {
                // CAR can observe cancellation directly through the request
                // token. Mirror that intent into the host classifier so it
                // cannot turn the resulting kill exit code into a failure.
                info.StopReason = RunStopReason.Cancelled;
            }
            var status = RunStatusClassifier.Classify(exitCode, info.StopReason);
            var terminalOutcome = TerminalRunOutcomeClassifier.Classify(
                status,
                info.OutputBuffer.ToList(),
                duration,
                exitCode: exitCode);
            status = TerminalRunOutcomeClassifier.ExecutionStatusFor(terminalOutcome, status);

            var finalExecution = info.Execution with
            {
                Status = status,
                ExitCode = exitCode,
                DurationSeconds = duration,
                RunOutcome = terminalOutcome.Kind,
            };
            info.Execution = finalExecution;

            var exitLine = new CliOutputLine
            {
                Timestamp = DateTime.UtcNow,
                Stream = "system",
                Text = $"[taskboard] {CliType} CLI exited: status={status}, exitCode={exitCode?.ToString() ?? "?"}, duration={duration:F1}s",
            };
            info.OutputBuffer.Add(exitLine);
            info.OutputLog.Append(exitLine);
            try { OnOutput?.Invoke(jobKey, exitLine); }
            catch (Exception ex) { _logger.LogWarning(ex, "OnOutput subscriber threw for CAR job {JobId}", jobKey); }

            var endOutcome = string.Equals(status, RunStatuses.Completed, StringComparison.OrdinalIgnoreCase)
                ? LibOutcome.Completed
                : string.Equals(status, RunStatuses.Stopped, StringComparison.OrdinalIgnoreCase)
                    ? LibOutcome.Stopped
                    : LibOutcome.Failed;
            var endReason = endOutcome switch
            {
                LibOutcome.Stopped => info.StopReason.ToString(),
                LibOutcome.Failed => info.LastTurnFailureReason ?? terminalOutcome.Reason,
                _ => null,
            };
            RaiseRunEvent(jobKey, new CliRunEvent.RunEnded(endOutcome, endReason, exitCode, duration)
            {
                RunId = jobKey,
            });

            try { info.ProcessReaper?.Terminate(); }
            catch (Exception __ex) { SilentCatch.Note(__ex, "BackendCarExecution: process-reaper terminate"); }

            ReleaseOutputResources(jobKey);
            _logger.LogInformation(
                "{Cli} CAR run finished for job {JobId}: exit={ExitCode}, duration={Duration:F1}s",
                CliType,
                jobKey,
                exitCode,
                duration);

            try { OnFinished?.Invoke(jobKey, finalExecution); }
            catch (Exception ex) { _logger.LogWarning(ex, "OnFinished subscriber threw for CAR job {JobId}", jobKey); }

            await CompletePostRunAsync(jobKey, finalExecution).ConfigureAwait(false);
            delivered = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CAR host finalization crashed for {Cli} job {JobId}", CliType, jobKey);
        }
        finally
        {
            bridge.Detach();
            try { driver.Forget(jobKey); }
            catch (Exception ex) { _logger.LogDebug(ex, "CAR Forget failed for {JobId}", jobKey); }
            if (delivered) AcknowledgeCarCompletion(jobKey, info, carLogPaths);
        }
    }

    private void AcknowledgeCarCompletion(string jobKey, ProcInfo info, StudioCarLogPathProvider carLogPaths)
    {
        // Keep the result discoverable until post-run delivery returns. A
        // replacement backend can redeliver it under the current task fence.
        try
        {
            if (RemoveActiveJob(jobKey, info.Execution))
            {
                info.DurableWorker?.Delete();
                carLogPaths.DeleteRun(jobKey);
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "CAR completion cleanup failed for {JobId}", jobKey); }
        ScheduleEviction(jobKey, info);
    }

    private void AdoptDurableWorker(
        ActiveJob entry,
        DurableLocalCliProcess worker,
        DurableLocalCliObservation observation)
    {
        var carrier = observation.IsLive
            ? worker.OpenProcess()
            : Process.GetCurrentProcess();
        var execution = new CliExecution
        {
            JobId = entry.JobId,
            TaskKey = entry.TaskKey,
            ProcessId = entry.ProcessId,
            StartedAt = entry.StartedAt,
            Status = RunStatuses.Running,
            Model = entry.Model,
            ThinkingLevel = entry.ThinkingLevel,
        };
        var logDirectory = GetOutputLogDir(entry.TaskKey);
        var info = new ProcInfo(carrier, execution, entry.WorkingDirectory!)
        {
            OutputLogPath = logDirectory,
            OutputLog = new RunLogStore(logDirectory),
            LastStreamedAt = entry.StartedAt,
            PermissionMode = entry.PermissionMode,
            ContextMode = entry.ContextMode,
            SessionName = entry.SessionName,
            DurableWorker = worker,
            RecoveredTerminalPending = !observation.IsLive,
            RecoveredAfterStartup = true,
        };
        var recoveredOutput = RunLogStore.ReadMerged(logDirectory);
        info.OutputBuffer.AddRange(recoveredOutput);
        if (CliType == CliTypes.Gemini)
        {
            foreach (var line in recoveredOutput)
                RecoverAgySession(entry.TaskKey, info, line.Stream, line.Text);
        }
        _processes[entry.TaskKey] = info;

        _logger.LogInformation(
            "Reattached durable {Cli} worker for {JobId} (PID {Pid}, state={State}, cursor={Cursor})",
            CliType,
            entry.JobId,
            entry.ProcessId,
            observation.IsLive ? "running" : observation.Result is null ? "lost" : "result-ready",
            worker.ReadUnacknowledged().Count);

        _ = MonitorRecoveredDurableWorkerAsync(entry, info, worker);
    }

    private async Task MonitorRecoveredDurableWorkerAsync(
        ActiveJob entry,
        ProcInfo info,
        DurableLocalCliProcess worker)
    {
        // ProjectRunner is the authority bridge. Do not publish output or a
        // terminal callback until it has revalidated the card's Progress fence.
        var authorityDeadline = DateTime.UtcNow.AddSeconds(30);
        while (Volatile.Read(ref info.RecoveryDisposition) == 0
               && DateTime.UtcNow < authorityDeadline)
            await Task.Delay(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        if (Volatile.Read(ref info.RecoveryDisposition) != 1)
        {
            worker.Kill();
            info.RecoveredTerminalPending = false;
            ReleaseOutputResources(entry.TaskKey);
            AcknowledgeCarCompletion(entry.TaskKey, info, new StudioCarLogPathProvider(this, entry.CarLogId));
            return;
        }

        while (true)
        {
            DrainRecoveredDurableOutput(entry.TaskKey, info, worker);
            var observation = worker.Inspect(entry.WorkingDirectory!);
            if (observation.Result is not null)
            {
                DrainRecoveredDurableOutput(entry.TaskKey, info, worker);
                await FinishRecoveredDurableRunAsync(entry, info, observation.Result, lostDetail: null);
                return;
            }
            if (!observation.IsLive)
            {
                await FinishRecoveredDurableRunAsync(entry, info, result: null, observation.Detail);
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), CancellationToken.None);
        }
    }

    private void DrainRecoveredDurableOutput(
        string jobKey,
        ProcInfo info,
        DurableLocalCliProcess worker)
    {
        foreach (var line in worker.ReadUnacknowledged())
        {
            RecoverAgySession(jobKey, info, line.Stream, line.Text);
            HandleCarOutput(jobKey, info, new CliOutputLine
            {
                Timestamp = line.Timestamp,
                Stream = line.Stream,
                Text = line.Text,
            });
            worker.Acknowledge(line.Sequence);
        }
    }

    private async Task FinishRecoveredDurableRunAsync(
        ActiveJob entry,
        ProcInfo info,
        DurableLocalCliResult? result,
        string? lostDetail)
    {
        if (Interlocked.Exchange(ref info.FinalizationStarted, 1) != 0) return;
        var jobKey = entry.TaskKey;

        try
        {
            info.RecoveredTerminalPending = false;
            var exitCode = result?.ExitCode ?? -1;
            if (result is null)
            {
                var lost = new CliOutputLine
                {
                    Timestamp = DateTime.UtcNow,
                    Stream = "system",
                    Text = "[taskboard] [run-lost-across-restart] The durable worker could not be "
                           + $"reattached: {lostDetail ?? "worker and result are absent"}.",
                };
                info.OutputBuffer.Add(lost);
                info.OutputLog.Append(lost);
                try { OnOutput?.Invoke(jobKey, lost); }
                catch (Exception ex) { _logger.LogWarning(ex, "Lost-run output subscriber threw for {JobId}", jobKey); }
            }

            var completedAt = result?.CompletedAtUtc ?? DateTime.UtcNow;
            var duration = Math.Max(0, (completedAt - info.Execution.StartedAt).TotalSeconds);
            var status = RunStatusClassifier.Classify(exitCode, info.StopReason);
            var terminal = TerminalRunOutcomeClassifier.Classify(
                status,
                info.OutputBuffer.ToList(),
                duration,
                exitCode: exitCode);
            status = TerminalRunOutcomeClassifier.ExecutionStatusFor(terminal, status);
            var finalExecution = info.Execution with
            {
                Status = status,
                ExitCode = exitCode,
                DurationSeconds = duration,
                RunOutcome = terminal.Kind,
            };
            info.Execution = finalExecution;

            var exitLine = new CliOutputLine
            {
                Timestamp = DateTime.UtcNow,
                Stream = "system",
                Text = $"[taskboard] {CliType} CLI exited after restart bridge: status={status}, "
                       + $"exitCode={exitCode}, duration={duration:F1}s",
            };
            info.OutputBuffer.Add(exitLine);
            info.OutputLog.Append(exitLine);
            try { OnOutput?.Invoke(jobKey, exitLine); }
            catch (Exception ex) { _logger.LogWarning(ex, "Recovered exit output subscriber threw for {JobId}", jobKey); }

            var endOutcome = string.Equals(status, RunStatuses.Completed, StringComparison.OrdinalIgnoreCase)
                ? LibOutcome.Completed
                : string.Equals(status, RunStatuses.Stopped, StringComparison.OrdinalIgnoreCase)
                    ? LibOutcome.Stopped
                    : LibOutcome.Failed;
            RaiseRunEvent(jobKey, new CliRunEvent.RunEnded(
                endOutcome,
                result is null ? "run lost across restart" : null,
                exitCode,
                duration)
            {
                RunId = jobKey,
            });

            ReleaseOutputResources(jobKey);
            try { OnFinished?.Invoke(jobKey, finalExecution); }
            catch (Exception ex) { _logger.LogWarning(ex, "Recovered OnFinished subscriber threw for {JobId}", jobKey); }

            await CompletePostRunAsync(jobKey, finalExecution).ConfigureAwait(false);
            AcknowledgeCarCompletion(jobKey, info, new StudioCarLogPathProvider(this, entry.CarLogId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Recovered durable finalization crashed for {JobId}", jobKey);
        }
    }

    private void ReportDurableWorkerLost(ActiveJob entry, string detail)
    {
        var logDirectory = GetOutputLogDir(entry.TaskKey);
        using var log = new RunLogStore(logDirectory);
        log.Append(new CliOutputLine
        {
            Timestamp = DateTime.UtcNow,
            Stream = "system",
            Text = $"[taskboard] [run-lost-across-restart] Durable worker adoption failed: {detail}",
        });
    }

    /// <summary>
    /// CAR emits typed protocol events before the matching raw stdout callback,
    /// while stderr diagnostics can follow their raw callback. Correlate both
    /// orders while keeping Studio's synchronous usage-ledger contract intact.
    /// </summary>
    private sealed class CarCallbackBridge(
        GenericCliExecutionService owner,
        ICliDriver driver,
        string jobKey,
        ModelInvocationCapture? capture)
    {
        private readonly object _gate = new();
        private readonly Queue<CallbackBatch> _ready = new();
        private readonly List<CliRunEvent> _pendingEvents = [];
        private readonly Queue<string> _recentUnmatchedStdErr = new();
        private ProcInfo? _info;
        private StudioCarLogPathProvider? _logPaths;
        private CliRunEvent.RunStarted? _runStarted;
        private bool _runStartedPublishRequested;
        private bool _runStartedPublished;
        private bool _draining;
        private bool _detached;

        public void Subscribe()
        {
            driver.OnOutput += OnCarOutput;
            driver.OnRunEvent += OnCarRunEvent;
            driver.OnFinished += OnCarFinished;
        }

        public void Detach()
        {
            lock (_gate)
            {
                if (_detached) return;
                _detached = true;
            }
            driver.OnOutput -= OnCarOutput;
            driver.OnRunEvent -= OnCarRunEvent;
            driver.OnFinished -= OnCarFinished;
            capture?.Dispose();
        }

        public void Attach(ProcInfo info, StudioCarLogPathProvider logPaths)
        {
            lock (_gate)
            {
                _info = info;
                _logPaths = logPaths;
            }
            Drain();
        }

        public void PublishRunStarted(ProcInfo info)
        {
            CliRunEvent.RunStarted? started;
            lock (_gate)
            {
                _runStartedPublishRequested = true;
                started = _runStartedPublished ? null : _runStarted;
                if (started != null)
                {
                    _runStarted = null;
                    _runStartedPublished = true;
                }
            }
            if (started != null)
                owner.RaiseRunEvent(jobKey, owner.NormalizeCarEvent(started));
        }

        private void OnCarRunEvent(string id, CliRunEvent evt)
        {
            if (!string.Equals(id, jobKey, StringComparison.Ordinal)) return;
            var shouldDrain = false;
            CliRunEvent.RunStarted? startedToPublish = null;
            lock (_gate)
            {
                if (_detached) return;
                if (evt is CliRunEvent.RunStarted started)
                {
                    if (_runStartedPublishRequested && !_runStartedPublished)
                    {
                        _runStartedPublished = true;
                        startedToPublish = started;
                    }
                    else if (!_runStartedPublished)
                    {
                        _runStarted = started;
                    }
                }
                // Studio owns the terminal classifier. Forwarding CAR's
                // exit-code-only RunEnded here can disagree with the sentinel,
                // EmptyFastExit, or deliberate-stop outcome applied later.
                else if (evt is not CliRunEvent.RunEnded)
                {
                    // CAR can report stderr before its typed diagnostic.
                    var followsStderr = RawDetailOf(evt) is { } detail && RemoveRecentStdErr(detail);
                    // A quota probe can finish after the last output line. The
                    // wait has no matching raw line and may need a Stop to end.
                    if (followsStderr || evt is CliRunEvent.QuotaWaitStarted or CliRunEvent.QuotaWaitEnded)
                    {
                        _ready.Enqueue(new CallbackBatch(null, [evt], Finished: null));
                        shouldDrain = true;
                    }
                    else
                    {
                        _pendingEvents.Add(evt);
                    }
                }
            }
            if (startedToPublish != null)
                owner.RaiseRunEvent(jobKey, owner.NormalizeCarEvent(startedToPublish));
            if (shouldDrain) Drain();
        }

        private void OnCarOutput(string id, CliOutputLine line)
        {
            if (!string.Equals(id, jobKey, StringComparison.Ordinal)) return;

            if (line.Stream == "stdout") capture?.Observe(line.Text);
            var isCarStartedMarker = string.Equals(line.Stream, "system", StringComparison.OrdinalIgnoreCase)
                                     && line.Text.StartsWith("[runner] Started ", StringComparison.Ordinal);
            lock (_gate)
            {
                if (_detached) return;
                // Diagnostics and Unknown events carry the source line. Use
                // that correlation for stderr in either callback order instead
                // of deferring them until unrelated stdout or process exit.
                var events = TakePendingEventsForLine(line);
                if (string.Equals(line.Stream, "stderr", StringComparison.OrdinalIgnoreCase)
                    && events.Count == 0)
                {
                    _recentUnmatchedStdErr.Enqueue(line.Text);
                    while (_recentUnmatchedStdErr.Count > 64)
                        _recentUnmatchedStdErr.Dequeue();
                }
                _ready.Enqueue(new CallbackBatch(
                    isCarStartedMarker ? null : line,
                    events,
                    Finished: null));
            }
            Drain();
        }

        private List<CliRunEvent> TakePendingEventsForLine(CliOutputLine line)
        {
            var isStdErr = string.Equals(
                line.Stream,
                "stderr",
                StringComparison.OrdinalIgnoreCase);
            var result = new List<CliRunEvent>();
            for (var i = 0; i < _pendingEvents.Count;)
            {
                var evt = _pendingEvents[i];
                var carriesRawDetail = evt is CliRunEvent.Diagnostic
                                       or CliRunEvent.Unknown;
                var rawDetailMatches = evt switch
                {
                    CliRunEvent.Diagnostic diagnostic => string.Equals(
                        diagnostic.RawDetail,
                        line.Text,
                        StringComparison.Ordinal),
                    CliRunEvent.Unknown unknown => string.Equals(
                        unknown.RawDetail,
                        line.Text,
                        StringComparison.Ordinal),
                    _ => false,
                };
                var belongsToLine = isStdErr
                    ? carriesRawDetail && rawDetailMatches
                    : !carriesRawDetail || rawDetailMatches;
                if (!belongsToLine)
                {
                    i++;
                    continue;
                }

                result.Add(evt);
                _pendingEvents.RemoveAt(i);
            }
            return result;
        }

        private bool RemoveRecentStdErr(string rawDetail)
        {
            var found = false;
            var retained = new Queue<string>();
            while (_recentUnmatchedStdErr.Count > 0)
            {
                var candidate = _recentUnmatchedStdErr.Dequeue();
                if (!found && string.Equals(candidate, rawDetail, StringComparison.Ordinal))
                {
                    found = true;
                    continue;
                }
                retained.Enqueue(candidate);
            }
            while (retained.Count > 0)
                _recentUnmatchedStdErr.Enqueue(retained.Dequeue());
            return found;
        }

        private static string? RawDetailOf(CliRunEvent evt)
            => evt switch
            {
                CliRunEvent.Diagnostic diagnostic => diagnostic.RawDetail,
                CliRunEvent.Unknown unknown => unknown.RawDetail,
                _ => null,
            };

        private void OnCarFinished(string id, CarRunInfo run)
        {
            if (!string.Equals(id, jobKey, StringComparison.Ordinal)) return;
            capture?.Finish(string.Equals(run.Status, "stopped", StringComparison.OrdinalIgnoreCase)
                ? "cancelled" : run.ExitCode == 0 ? "completed" : "failed");
            lock (_gate)
            {
                if (_detached) return;
                _ready.Enqueue(new CallbackBatch(null, TakePendingEvents(), run));
            }
            Drain();
        }

        private List<CliRunEvent> TakePendingEvents()
        {
            var result = _pendingEvents.ToList();
            _pendingEvents.Clear();
            return result;
        }

        private void Drain()
        {
            lock (_gate)
            {
                if (_draining || _info == null || _logPaths == null) return;
                _draining = true;
            }

            try
            {
                while (true)
                {
                    CallbackBatch batch;
                    ProcInfo info;
                    StudioCarLogPathProvider logPaths;
                    lock (_gate)
                    {
                        if (_ready.Count == 0) return;
                        batch = _ready.Dequeue();
                        info = _info!;
                        logPaths = _logPaths!;
                    }

                    if (owner.CliType == CliTypes.Gemini)
                    {
                        foreach (var evt in batch.Events)
                            owner.CaptureAgySession(info, evt);
                    }
                    if (batch.RawLine != null)
                        owner.HandleCarOutput(jobKey, info, batch.RawLine);
                    foreach (var evt in batch.Events)
                        owner.RaiseRunEvent(jobKey, owner.NormalizeCarEvent(evt, batch.RawLine));
                    if (batch.Finished != null)
                    {
                        _ = owner.FinishCarRunAsync(jobKey, info, batch.Finished, driver, this, logPaths);
                        return;
                    }
                }
            }
            finally
            {
                var restart = false;
                lock (_gate)
                {
                    _draining = false;
                    // Close the enqueue-vs-empty lost-wakeup window: a callback
                    // can append after the loop observes an empty queue but
                    // before this finally block clears _draining.
                    restart = !_detached
                              && _info != null
                              && _logPaths != null
                              && _ready.Count > 0;
                }
                if (restart) Drain();
            }
        }

        private sealed record CallbackBatch(
            CliOutputLine? RawLine,
            IReadOnlyList<CliRunEvent> Events,
            CarRunInfo? Finished);
    }

    private sealed class StudioCarLogPathProvider(GenericCliExecutionService owner, string? turnId) : IRunLogPathProvider
    {
        private string BaseDirectory
        {
            get
            {
                var taskRepo = owner._configuration["TaskRepository"];
                var root = !string.IsNullOrWhiteSpace(taskRepo)
                    ? Path.Combine(taskRepo, ".runtime", "car-cli-output")
                    : Path.Combine(AppContext.BaseDirectory, "runtime", "car-cli-output");
                Directory.CreateDirectory(root);
                return root;
            }
        }

        public string GetRunLogDirectory(string runId)
            => Path.Combine(BaseDirectory, SanitizeForFile($"{owner.CliType}-{runId}")
                + (turnId is null ? "" : $"-{SanitizeForFile(turnId)}"));

        public string GetActiveJobsFile()
            => Path.Combine(BaseDirectory, $"active-runs-{SanitizeForFile(owner.CliType)}.json");

        public void DeleteRun(string runId)
        {
            try
            {
                var path = GetRunLogDirectory(runId);
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch (Exception ex)
            {
                owner._logger.LogDebug(ex, "Could not delete CAR mirror log for {RunId}", runId);
            }
        }
    }
}
