using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using CodingAgentRunner;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Delegation;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;
// The runner's own wire model also declares a CliOutputLine; the CAR event
// payload type must resolve to the library's.
using CarOutputLine = CodingAgentRunner.Model.CliOutputLine;

namespace AgentRunner;

/// <summary>
/// One read-only CLI turn through the quota-resolved CAR driver, shared by
/// project chat and orchestrator decision jobs. The read-only sandbox, shared
/// provider configuration, disabled delegation, and prompt transport stay
/// identical across CLI families. Returns one raw <see cref="ProcessResult"/>
/// for the provider-specific response parser.
/// </summary>
internal static class ReadOnlyCarTurn
{
    public static async Task<ProcessResult> RunAsync(
        RunnerOptions options,
        string runId,
        string cliType,
        string prompt,
        string workingDirectory,
        string? model,
        string? thinkingLevel,
        string logFolder,
        string logPrefix,
        Action<int>? started,
        Action<string> log,
        CancellationToken timeoutToken,
        CancellationToken shutdown,
        int? maxOutputTokens = null,
        int? maxInputTokens = null,
        int? maxRawOutputBytes = null, ModelInvocationCapture? capture = null,
        Func<bool>? isHeavy = null, Action<string>? observeOutput = null,
        bool streamChat = false, string? artifactScratch = null)
    {
        using var admission = await ProviderProcessAdmission.ForHost().AcquireAsync(cliType, heavy: false, null, timeoutToken);
        var isAgy = cliType is "gemini" or "agy";
        if (artifactScratch is not null && !ChatArtifactSandbox.Supports(cliType))
            throw new InvalidOperationException($"{cliType} turns cannot write artifacts.");
        // AGT-5165: a turn with an artifact scratch folder may write there only. The CLI posture
        // is narrowed to that folder, and the checkout is checked and restored after the turn.
        var checkout = isAgy || artifactScratch is not null ? new AgyReadOnlyCheckout(workingDirectory) : null;
        if (checkout is not null && !await checkout.CaptureAsync(shutdown))
            throw new InvalidOperationException("A read-only turn requires a clean checkout.");
        var cliDirectory = artifactScratch is not null && cliType == "codex" ? artifactScratch : workingDirectory;
        var logDirectory = Path.Combine(Path.GetTempPath(), logFolder, runId);
        var runner = new CliRunner(
            new CliOptions
            {
                CodexPath = options.CodexCliBin,
                ClaudePath = options.ClaudeCliBin,
                AgyPath = options.AgyCliBin,
                Spawner = CliProcessSpawner.Decorate(startInfo =>
                {
                    if (streamChat && cliType == "claude"
                        && startInfo.ArgumentList.Contains("--output-format")
                        && startInfo.ArgumentList.Contains("stream-json")
                        && !startInfo.ArgumentList.Contains("--include-partial-messages"))
                        startInfo.ArgumentList.Add("--include-partial-messages");
                    if (isAgy)
                        startInfo.Environment[AgySandboxProbe.DisableAutoUpdate] = "true";
                    if (artifactScratch is not null)
                        ChatArtifactSandbox.Narrow(cliType, startInfo.ArgumentList, artifactScratch, startInfo.WorkingDirectory);
                }),
                AllowAgentGitMutation = true,
                Delegation = new DelegationOptions { Enabled = false },
            },
            logPaths: new TurnLogPathProvider(logDirectory));
        var driver = runner.Get(isAgy ? "agy" : cliType);
        var output = new BoundedTurnOutput(maxRawOutputBytes);
        var outputExceeded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<CliRunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnOutput(string id, CarOutputLine line)
        {
            if (!string.Equals(id, runId, StringComparison.Ordinal)) return;
            if (line.Stream == "stdout")
            {
                observeOutput?.Invoke(line.Text);
                capture?.Observe(line.Text);
            }
            if (!output.TryAppend(line.Stream, line.Text))
                outputExceeded.TrySetResult();
            else if (line.Stream == "stderr")
                log($"{logPrefix}-{cliType} stderr: {line.Text}");
        }

        void OnFinished(string id, CliRunInfo info)
        {
            if (string.Equals(id, runId, StringComparison.Ordinal)) finished.TrySetResult(info);
        }

        using var promotionStop = CancellationTokenSource.CreateLinkedTokenSource(timeoutToken);
        Task promotion = Task.CompletedTask;
        driver.OnOutput += OnOutput;
        driver.OnFinished += OnFinished;
        try
        {
            var environment = OutputCapEnvironment(cliType, maxOutputTokens) ?? new Dictionary<string, string>();
            if (cliType == "codex" && admission.SourceHome is { } sourceHome)
                environment["CODEX_HOME"] = sourceHome;
            CarWorkerExecution.ApplyThinkingEnvironment(environment, cliType, model, thinkingLevel);
            var (run, error) = await driver.StartAsync(
                new CliRunRequest
                {
                    RunId = runId,
                    Prompt = prompt,
                    WorkingDirectory = cliDirectory,
                    Model = model,
                    ThinkingLevel = thinkingLevel,
                    PermissionMode = CliPermissionModes.ReadOnly,
                    ContextMode = CliContextModes.Shared,
                    ExtraEnvironment = WorkerEdgeCredentialBoundary.BlankedOver(environment),
                    Tuning = DecisionCapTuning(cliType, maxOutputTokens, maxInputTokens),
                },
                shutdown);
            if (run is null)
                throw new InvalidOperationException($"{cliType} {logPrefix} run failed to start: {error}");
            capture?.Started();
            started?.Invoke(run.ProcessId);
            if (cliType == "claude" && isHeavy is not null)
                promotion = WatchPromotionAsync();

            var deadline = Task.Delay(Timeout.InfiniteTimeSpan, timeoutToken)
                .ContinueWith(_ => { }, TaskScheduler.Default);
            var completed = await Task.WhenAny(finished.Task, deadline, outputExceeded.Task);
            if (ReferenceEquals(completed, outputExceeded.Task))
            {
                driver.Stop(runId, RunStopReason.Watchdog);
                await Task.WhenAny(finished.Task, Task.Delay(TimeSpan.FromSeconds(10)));
                throw new InvalidDataException("one-shot raw output exceeds the byte cap");
            }
            if (!ReferenceEquals(completed, finished.Task))
            {
                driver.Stop(runId, RunStopReason.Watchdog);
                await Task.WhenAny(finished.Task, Task.Delay(TimeSpan.FromSeconds(10)));
                // Preserve the raw-spawn contract: a timed-out turn surfaces as the
                // cancellation the linked token produced, handled by the caller.
                timeoutToken.ThrowIfCancellationRequested();
            }

            var info = await finished.Task;
            if (output.Exceeded)
                throw new InvalidDataException("one-shot raw output exceeds the byte cap");
            return new ProcessResult(info.ExitCode ?? 1, output.Stdout, output.Stderr);
        }
        finally
        {
            await promotionStop.CancelAsync();
            await promotion;
            driver.OnOutput -= OnOutput;
            driver.OnFinished -= OnFinished;
            driver.Forget(runId);
            // Per-turn log hygiene is best effort; a leftover folder is logged, not fatal.
            try { if (Directory.Exists(logDirectory)) Directory.Delete(logDirectory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"{logPrefix}-{cliType} log-cleanup-failed path={logDirectory} error={ex.GetType().Name}: {ex.Message}");
            }
            if (checkout is not null && !await checkout.VerifyAndRestoreAsync())
                throw new InvalidOperationException("The agent changed the read-only checkout.");
        }

        async Task WatchPromotionAsync()
        {
            try
            {
                while (!isHeavy!()) await Task.Delay(TimeSpan.FromSeconds(1), promotionStop.Token);
                admission.Promote();
            }
            catch (OperationCanceledException) when (promotionStop.IsCancellationRequested) { }
        }
    }

    /// <summary>Claude Code reads its response cap from the environment.</summary>
    internal static Dictionary<string, string>? OutputCapEnvironment(string cliType, int? maxOutputTokens)
        => maxOutputTokens is > 0 && string.Equals(cliType, "claude", StringComparison.OrdinalIgnoreCase)
            ? new() { ["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] = maxOutputTokens.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) }
            : null;

    /// <summary>
    /// Codex accepts the total context window, including output and framing, as
    /// <c>-c model_context_window=N</c>. Codex has no output-cap key: 0.166 ignored
    /// <c>model_max_output_tokens</c> and 0.175 and later refuse to start with it
    /// (only legacy keys pass <c>-c</c>), so the store enforces the output envelope.
    /// </summary>
    internal static Dictionary<string, string>? DecisionCapTuning(string cliType,
        int? maxOutputTokens, int? maxInputTokens)
        => maxInputTokens is > 0 && string.Equals(cliType, "codex", StringComparison.OrdinalIgnoreCase)
            ? new()
            {
                ["model_context_window"] = (maxInputTokens.Value + Math.Max(0, maxOutputTokens ?? 0))
                    .ToString(System.Globalization.CultureInfo.InvariantCulture),
            }
            : null;

    /// <summary>Keeps CAR's per-run output log inside a per-turn temp folder that is deleted with the turn.</summary>
    private sealed class TurnLogPathProvider(string directory) : IRunLogPathProvider
    {
        public string GetRunLogDirectory(string runId) => directory;
        public string GetActiveJobsFile() => Path.Combine(directory, "active-runs.json");
    }
}

/// <summary>Counts the UTF-8 bytes retained from both CLI streams, including line separators.</summary>
internal sealed class BoundedTurnOutput(int? maxBytes)
{
    private readonly object _gate = new();
    private readonly System.Text.StringBuilder _stdout = new();
    private readonly System.Text.StringBuilder _stderr = new();
    private long _bytes;
    private bool _exceeded;

    public bool Exceeded { get { lock (_gate) return _exceeded; } }
    public string Stdout { get { lock (_gate) return _stdout.ToString(); } }
    public string Stderr { get { lock (_gate) return _stderr.ToString(); } }

    public bool TryAppend(string stream, string text)
    {
        if (stream is not ("stdout" or "stderr")) return true;
        lock (_gate)
        {
            if (_exceeded) return false;
            var added = (long)System.Text.Encoding.UTF8.GetByteCount(text)
                + System.Text.Encoding.UTF8.GetByteCount(Environment.NewLine);
            if (maxBytes is { } cap && _bytes + added > cap)
            {
                _exceeded = true;
                return false;
            }
            (stream == "stdout" ? _stdout : _stderr).AppendLine(text);
            _bytes += added;
            return true;
        }
    }
}
