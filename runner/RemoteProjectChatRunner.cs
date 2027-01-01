using AgentStudio.ChatSessions;
using AgentStudio.CliHosting;
using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Executes one claimed project-chat turn in a dedicated read-only worktree of
/// the same project cache used by card runs. The checkout is persistent across
/// turns, but every claim fetches and resets it to the configured project branch
/// before the quota-resolved CLI starts.
/// </summary>
public sealed class RemoteProjectChatRunner
{
    private static readonly TimeSpan SessionRenewInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan InterruptLimit = TimeSpan.FromSeconds(5);
    private readonly RunnerOptions _options;
    private readonly TaskServerClient _client;
    private readonly Action<string> _log;
    private readonly RunnerChatSessions? _sessions;
    private int _processId;
    private DateTime _startedAt;
    private DateTime? _lastCpuSampleAt;
    private TimeSpan _lastCpuTime;
    private int _highCpuSamples;

    internal bool IsCpuHeavy => Volatile.Read(ref _highCpuSamples) >= 2;

    public RemoteProjectChatRunner(RunnerOptions options, TaskServerClient client, Action<string> log)
        : this(options, client, log, null)
    {
    }

    internal RemoteProjectChatRunner(
        RunnerOptions options,
        TaskServerClient client,
        Action<string> log,
        RunnerChatSessions? sessions)
    {
        _options = options;
        _client = client;
        _log = log;
        _sessions = sessions;
    }

    public async Task<int> RunAsync(RemoteChatWorkItem work, CancellationToken shutdown)
    {
        _startedAt = DateTime.UtcNow;
        // AGT-5165: an artifact turn runs one-shot, because only a one-shot process gets the posture
        // narrowed to its scratch folder; a session keeps the read-only posture it was opened with.
        var artifactTurn = work.Artifacts && ChatArtifactSandbox.Supports(CliTypeOf(work));
        if (work.Kind == RemoteChatWorkKinds.Turn && work.Session is not null && artifactTurn)
            _log($"project-chat-session-skipped workId={work.WorkId} reason=artifacts; running one-shot");
        if (work.Kind == RemoteChatWorkKinds.Turn && work.Session is { } sessionTurn && _sessions is not null
            && !artifactTurn && _options.ChatSessions && RunnerChatSessions.Supports(CliTypeOf(work))
            && !string.IsNullOrWhiteSpace(work.Prompt) && !string.IsNullOrWhiteSpace(work.Model)
            && await RunInSessionAsync(work, sessionTurn, _sessions, shutdown) is { } exitCode)
            return exitCode;

        ChatExecutionContext? executionContext = null;
        ProjectChatWorkspace? workspace = null;
        ModelInvocationCapture? capture = null;
        string? artifactScratch = null;
        var timing = new RemoteChatOutputTiming();
        using var renewStop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        // A stop in Studio ends the one-shot process like its time limit does.
        using var stopRequested = new CancellationTokenSource();
        var renewTask = RenewUntilStoppedAsync(work, renewStop.Token, stopRequested);
        try
        {
            workspace = new ProjectChatWorkspace(
                _options, work.ProjectId, work.RepositoryUrl, work.DefaultBranch, _log);
            var checkout = await workspace.PrepareAsync(shutdown);
            executionContext = new ChatExecutionContext(
                "remote",
                _options.Hostname,
                checkout.RepoPath,
                checkout.Branch,
                checkout.HeadSha,
                "ready",
                DateTime.UtcNow);

            _log(
                $"project-chat-execution-context host={_options.Hostname} " +
                $"path={checkout.RepoPath} branch={checkout.Branch} head={checkout.HeadSha}");

            if (work.Kind == RemoteChatWorkKinds.Inspect)
            {
                return await CompleteAsync(
                    work, success: true, replyText: "", error: null,
                    work.Model, tokenUsage: null, executionContext, shutdown);
            }

            if (string.IsNullOrWhiteSpace(work.Prompt) || string.IsNullOrWhiteSpace(work.Model))
                throw new InvalidOperationException("Claimed project-chat turn has no prompt or model.");

            var cliType = CliTypeOf(work);
            // AGT-5165: an artifact turn gets a fresh scratch folder outside the checkout; it is
            // the only place the CLI may write. Codex runs from it, Claude from the checkout.
            if (artifactTurn)
            {
                try { artifactScratch = ChatArtifactRules.CreateScratch(ArtifactScratchRoot, work.WorkId); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // Without a scratch folder the turn keeps its read-only posture and writes nothing.
                    _log($"project-chat-artifact-scratch-unavailable workId={work.WorkId} error={ex.GetType().Name}: {ex.Message}");
                }
            }
            var toolDirectory = artifactScratch is not null && cliType == "codex"
                ? $"Tool calls run from the artifact folder {artifactScratch}; read the repository at {checkout.RepoPath}."
                : null;
            var artifactInstructions = artifactScratch is null ? ""
                : "\n\n" + ChatArtifactRules.Instructions(artifactScratch, checkout.RepoPath);
            var contextPrompt = ExecutionContextBlock(checkout, toolDirectory) + work.Prompt + artifactInstructions;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown, stopRequested.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(_options.RunTimeoutSeconds));
            _log($"project-chat-agent-start engine=car cli={cliType} path={checkout.RepoPath} model={work.Model} thinking={work.ThinkingLevel ?? "default"}");
            // T1c (AGT-2370): this CLI start path runs through CAR with
            // PermissionMode=read-only. AGT-2751 selects the driver from the
            // server-resolved CLI family while preserving the same posture.
            capture = ClaimedInvocationCapture.Create(_options, work.UsageGrant, cliType, _log);
            var progress = new RemoteChatProgressPump(work, _options.RunnerId, _client, _log, shutdown);
            ProcessResult process;
            try
            {
                process = await RunAgentThroughCarAsync(
                    work, cliType, checkout, contextPrompt, timeout.Token, shutdown, capture,
                    line => progress.Enqueue(timing.Observe(line)), artifactScratch);
            }
            finally
            {
                await progress.FinishAsync();
            }
            var parsed = cliType switch
            {
                "claude" => ParseClaude(process, work.Model!),
                "gemini" or "agy" => ParseAgy(process),
                _ => ParseCodex(process, work.Model!),
            };
            capture?.Finish(parsed.Success ? "completed" : "failed");
            var artifacts = !parsed.Success || !artifactTurn ? null
                : artifactScratch is not null ? CollectArtifacts(artifactScratch)
                : [new("artifacts", Rejection: "No artifact was saved: the folder for its files could not be created.")];
            return await CompleteAsync(
                work, parsed.Success, parsed.ReplyText, parsed.ErrorMessage,
                parsed.TokenUsage?.Model ?? work.Model, parsed.TokenUsage, executionContext, shutdown,
                parsed.ProviderThreadId, timing, artifacts: artifacts);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            capture?.Finish("cancelled");
            throw;
        }
        catch (Exception ex)
        {
            capture?.Finish("failed");
            _log($"project-chat-work-failed workId={work.WorkId} error={ex.GetType().Name}: {ex.Message}");
            return await CompleteAsync(
                work, success: false, replyText: "", error: ex.Message,
                work.Model, tokenUsage: null, executionContext, CancellationToken.None, timing: timing);
        }
        finally
        {
            capture?.Dispose();
            if (artifactScratch is not null)
            {
                try { ChatArtifactRules.DeleteScratch(artifactScratch); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log($"project-chat-artifact-scratch-cleanup-failed path={artifactScratch} error={ex.GetType().Name}: {ex.Message}");
                }
            }
            workspace?.Release();
            renewStop.Cancel();
            try { await renewTask; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log($"project-chat-renew-loop-ended error={ex.Message}"); }
        }
    }

    private static string CliTypeOf(RemoteChatWorkItem work)
        => string.IsNullOrWhiteSpace(work.CliType) ? "codex" : work.CliType.Trim().ToLowerInvariant();

    private string ExecutionContextBlock(ProjectChatCheckout checkout, string? toolDirectory = null) => $"""
        === EXECUTION CONTEXT ===
        This project chat is executing on remote host "{_options.Hostname}".
        Repository checkout: {checkout.RepoPath}
        Branch context: {checkout.Branch}
        HEAD: {checkout.HeadSha}
        {toolDirectory ?? "Tool calls run from that exact checkout."} When the user asks where you are executing, use these values.


        """;

    /// <summary>
    /// One turn in the conversation's CLI session (E1). The session keeps its
    /// own checkout, prepared again before each turn. While the turn runs, the
    /// claim renews every 250 ms: the renew reports the session's steer
    /// capability and follow-up deliveries and receives a stop or messages to
    /// steer. Returns null when no session could take the turn before any
    /// output, so the caller runs it one-shot.
    /// </summary>
    private async Task<int?> RunInSessionAsync(RemoteChatWorkItem work, RemoteChatSessionTurn turn,
        RunnerChatSessions sessions, CancellationToken shutdown)
    {
        var cliType = CliTypeOf(work);
        ProjectChatCheckout? opened = null;
        PooledChatSession? session;
        try
        {
            session = await sessions.Pool.AcquireAsync($"{work.ProjectId}\n{turn.ConversationKey}",
                new ChatSessionSpec(cliType, work.Model, work.ThinkingLevel, work.RepositoryUrl + "\n" + work.DefaultBranch),
                async token =>
                {
                    var workspace = new ProjectChatWorkspace(
                        _options, work.ProjectId, work.RepositoryUrl, work.DefaultBranch, _log);
                    try
                    {
                        opened = await workspace.PrepareAsync(token);
                        var cli = await sessions.Factory.OpenAsync(new ChatCliSessionRequest(cliType, work.Model,
                            opened.RepoPath, RunnerChatSessions.IdleLimit + TimeSpan.FromMinutes(1)), token);
                        return (cli, new SessionCheckout(workspace));
                    }
                    catch
                    {
                        workspace.Release();
                        throw;
                    }
                }, shutdown);
        }
        catch (Exception ex) when (!shutdown.IsCancellationRequested)
        {
            _log($"project-chat-session-unavailable workId={work.WorkId} cli={cliType} reason={ex.GetType().Name}: {ex.Message}; running one-shot");
            return null;
        }
        if (session is null)
        {
            _log($"project-chat-session-unavailable workId={work.WorkId} cli={cliType} reason=no free session; running one-shot");
            return null;
        }

        var retire = false;
        ChatExecutionContext? executionContext = null;
        ModelInvocationCapture? capture = null;
        var deliveries = new ConcurrentQueue<ChatFollowUpReport>();
        var progress = new RemoteChatProgressPump(work, _options.RunnerId, _client, _log, shutdown);
        try
        {
            var checkout = (SessionCheckout)session.Resource!;
            var prepared = opened ?? await checkout.Workspace.PrepareAsync(shutdown);
            executionContext = new ChatExecutionContext("remote", _options.Hostname, prepared.RepoPath,
                prepared.Branch, prepared.HeadSha, "ready", DateTime.UtcNow);
            var context = ExecutionContextBlock(prepared);
            var prompt = session.PromptFor(turn.ContextHash, context + work.Prompt, turn.RefreshPrompt, turn.UserText,
                turn.ArtifactNotes);
            if (!session.Fresh && checkout.Head != prepared.HeadSha) prompt = context + prompt;

            var environment = ReadOnlyCarTurn.OutputCapEnvironment(cliType, null) ?? new Dictionary<string, string>();
            CarWorkerExecution.ApplyThinkingEnvironment(environment, cliType, work.Model, work.ThinkingLevel);
            var observer = new ChatSessionTurn(session.Session, cliType, work.Model, work.ThinkingLevel,
                item => progress.Enqueue([item]), deliveries.Enqueue, sessions.Logger,
                WorkerEdgeCredentialBoundary.BlankedOver(environment));
            session.Active = observer;
            _log($"project-chat-agent-start engine=car-session cli={cliType} path={prepared.RepoPath} model={work.Model} fresh={session.Fresh}");
            if (!await observer.StartAsync(prompt))
            {
                retire = true;
                return null;
            }
            // The session reports usage per turn, not as raw frames: the record keeps timing and outcome.
            capture = ClaimedInvocationCapture.Create(_options, work.UsageGrant, cliType, _log);
            capture?.Started();

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            using var renewing = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            var renew = RenewSessionTurnAsync(work, session, observer, deliveries, stop, renewing.Token);
            var outcome = await observer.WaitAsync(stop.Token, TimeSpan.FromSeconds(_options.RunTimeoutSeconds),
                InterruptLimit);
            await renewing.CancelAsync();
            try { await renew; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log($"project-chat-session-renew-ended error={ex.Message}"); }
            await progress.FinishAsync();
            retire = !outcome.Settled;
            if (outcome.StartFailed)
            {
                retire = true;
                capture?.Finish("failed");
                _log($"project-chat-session-start-failed workId={work.WorkId} cli={cliType}; running one-shot");
                return null;
            }

            session.Received(turn.ContextHash, turn.ArtifactNotes);
            checkout.Head = prepared.HeadSha;
            var result = observer.Result();
            var error = outcome.Stopped ? "The chat turn was stopped."
                : outcome.TimedOut ? "The chat turn did not finish in time." : result.Error;
            capture?.Finish(outcome.Stopped ? "cancelled" : error is null && result.Success ? "completed" : "failed");
            return await CompleteAsync(work, result.Success && !outcome.TimedOut && !outcome.Stopped, result.Reply,
                error, work.Model, result.Usage, executionContext, shutdown, result.ProviderThreadId ?? session.ProviderThreadId,
                firstEventAt: observer.FirstEventAt, firstTextAt: observer.FirstTextAt,
                session: new RemoteChatSessionState(observer.CanSteer, Drain(deliveries)));
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            retire = true;
            throw;
        }
        catch (Exception ex)
        {
            retire = true;
            capture?.Finish("failed");
            await progress.FinishAsync();
            _log($"project-chat-work-failed workId={work.WorkId} error={ex.GetType().Name}: {ex.Message}");
            return await CompleteAsync(work, success: false, replyText: "", error: ex.Message, work.Model,
                tokenUsage: null, executionContext, CancellationToken.None,
                session: new RemoteChatSessionState(false, Drain(deliveries)));
        }
        finally
        {
            capture?.Dispose();
            await progress.FinishAsync();
            await sessions.Pool.ReleaseAsync(session, retire);
        }
    }

    private async Task RenewSessionTurnAsync(RemoteChatWorkItem work, PooledChatSession session,
        ChatSessionTurn observer, ConcurrentQueue<ChatFollowUpReport> deliveries, CancellationTokenSource stop,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(SessionRenewInterval, ct);
            _processId = session.ProcessId ?? 0;
            var now = DateTime.UtcNow;
            var reported = Drain(deliveries);
            var renewed = await _client.RenewProjectChatWorkAsync(
                new RemoteChatWorkRenewRequest(
                    work.WorkId, work.ClaimToken, _options.RunnerId,
                    InteractiveChatAdmission.IsHeavy(_startedAt, now, IsCpuHeavy),
                    SampleCpuPercent(now),
                    new RemoteChatSessionState(observer.CanSteer, reported)),
                ct);
            if (renewed is null)
            {
                // The claim is gone: nobody waits for this answer any more.
                _log($"project-chat-session-claim-stale workId={work.WorkId}");
                await stop.CancelAsync();
                return;
            }
            if (renewed.Stop)
            {
                await stop.CancelAsync();
                return;
            }
            foreach (var followUp in renewed.FollowUps ?? [])
                deliveries.Enqueue(await observer.SteerAsync(followUp.Id, followUp.Text, ct)
                    ?? new ChatFollowUpReport(followUp.Id, ChatFollowUpDeliveryStates.Queued,
                        "The turn ended before the CLI took the message."));
        }
    }

    private static IReadOnlyList<ChatFollowUpReport>? Drain(ConcurrentQueue<ChatFollowUpReport> queue)
    {
        var items = new List<ChatFollowUpReport>();
        while (queue.TryDequeue(out var item)) items.Add(item);
        return items.Count == 0 ? null : items;
    }

    /// <summary>
    /// One chat turn through the quota-resolved CAR driver. The read-only
    /// sandbox, shared provider configuration, disabled delegation, and prompt
    /// transport stay identical across CLI families. Returns one raw
    /// <see cref="ProcessResult"/> for the provider-specific response parser.
    /// </summary>
    private Task<ProcessResult> RunAgentThroughCarAsync(
        RemoteChatWorkItem work,
        string cliType,
        ProjectChatCheckout checkout,
        string contextPrompt,
        CancellationToken timeoutToken,
        CancellationToken shutdown, ModelInvocationCapture? capture, Action<string> observeOutput,
        string? artifactScratch)
        => ReadOnlyCarTurn.RunAsync(
            _options, work.WorkId, cliType, contextPrompt, checkout.RepoPath, work.Model,
            work.ThinkingLevel, "agent-chat-car", "project-chat", processId => _processId = processId,
            _log, timeoutToken, shutdown, capture: capture, observeOutput: observeOutput, streamChat: true,
            artifactScratch: artifactScratch,
            isHeavy: () => InteractiveChatAdmission.IsHeavy(_startedAt, DateTime.UtcNow, IsCpuHeavy));

    /// <summary>Scratch folders of artifact turns, beside the project caches and outside every checkout.</summary>
    internal string ArtifactScratchRoot => Path.Combine(_options.WorkDir, "chat-artifacts");

    private IReadOnlyList<ChatArtifactUpload> CollectArtifacts(string scratch)
    {
        try
        {
            var artifacts = ChatArtifactRules.Collect(scratch);
            _log($"project-chat-artifacts-collected count={artifacts.Count} rejected={artifacts.Count(item => item.Rejection is not null)}");
            return artifacts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"project-chat-artifacts-unreadable path={scratch} error={ex.GetType().Name}: {ex.Message}");
            return [new("artifacts", Rejection: "The artifacts of this turn could not be read: " + ex.Message)];
        }
    }

    private async Task<int> CompleteAsync(
        RemoteChatWorkItem work,
        bool success,
        string replyText,
        string? error,
        string? model,
        OrchestratorTokenUsage? tokenUsage,
        ChatExecutionContext? executionContext,
        CancellationToken ct,
        string? providerThreadId = null, RemoteChatOutputTiming? timing = null,
        DateTime? firstEventAt = null, DateTime? firstTextAt = null, RemoteChatSessionState? session = null,
        IReadOnlyList<ChatArtifactUpload>? artifacts = null)
    {
        var accepted = await _client.CompleteProjectChatWorkAsync(
            new RemoteChatWorkCompletionRequest(
                work.WorkId,
                work.ClaimToken,
                _options.RunnerId,
                success,
                replyText,
                model,
                tokenUsage,
                error,
                executionContext,
                work.CliType,
                work.ConfiguredCliType,
                work.ConfiguredModel,
                work.QuotaFallbackReason,
                providerThreadId, timing?.FirstEventAt ?? firstEventAt, timing?.FirstTextAt ?? firstTextAt, session,
                artifacts),
            ct);
        if (!accepted)
        {
            _log($"project-chat-completion-rejected workId={work.WorkId} reason=stale-claim");
            return 3;
        }
        return success ? 0 : 1;
    }

    private async Task RenewUntilStoppedAsync(RemoteChatWorkItem work, CancellationToken ct,
        CancellationTokenSource stopRequested)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            var now = DateTime.UtcNow;
            var cpuPercent = SampleCpuPercent(now);
            var renewed = await _client.RenewProjectChatWorkAsync(
                new RemoteChatWorkRenewRequest(
                    work.WorkId, work.ClaimToken, _options.RunnerId,
                    InteractiveChatAdmission.IsHeavy(_startedAt, now, IsCpuHeavy),
                    cpuPercent),
                ct);
            if (renewed is null)
                throw new InvalidOperationException($"Project-chat claim '{work.WorkId}' became stale.");
            if (renewed.Stop)
            {
                _log($"project-chat-stop-requested workId={work.WorkId}");
                await stopRequested.CancelAsync();
                return;
            }
        }
    }

    private double? SampleCpuPercent(DateTime now)
    {
        if (_processId <= 0) return null;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(_processId);
            var cpu = process.TotalProcessorTime;
            if (_lastCpuSampleAt is not { } previous)
            {
                _lastCpuSampleAt = now;
                _lastCpuTime = cpu;
                return null;
            }
            var wallSeconds = (now - previous).TotalSeconds;
            double? cpuPercent = wallSeconds <= 0 ? null
                : Math.Max(0, (cpu - _lastCpuTime).TotalSeconds / wallSeconds * 100);
            _lastCpuSampleAt = now;
            _lastCpuTime = cpu;
            Volatile.Write(ref _highCpuSamples,
                NextHighCpuSamples(_highCpuSamples, cpuPercent));
            return cpuPercent;
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    internal static int NextHighCpuSamples(int previous, double? cpuPercent)
        => cpuPercent >= 30 ? Math.Min(2, previous + 1) : 0;

    /// <summary>
    /// The project chat shows every message of the turn. A job that expects one
    /// answer sets <paramref name="lastMessageOnly"/>, because Codex can write a
    /// sentence before the message that holds the answer.
    /// </summary>
    internal static RemoteProjectChatResult ParseCodex(ProcessResult process, string model, bool requireMeter = false,
        bool lastMessageOnly = false)
    {
        var replies = new List<string>();
        string? turnError = null;
        OrchestratorTokenUsage? usage = null;
        string? providerThreadId = null;
        foreach (var line in process.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var typeNode) ? typeNode.GetString() : null;
                if (type == "thread.started" && root.TryGetProperty("thread_id", out var threadId))
                    providerThreadId = threadId.GetString();
                if (type == "item.completed"
                    && root.TryGetProperty("item", out var item)
                    && item.TryGetProperty("type", out var itemType)
                    && itemType.GetString() == "agent_message"
                    && item.TryGetProperty("text", out var text)
                    && !string.IsNullOrWhiteSpace(text.GetString()))
                {
                    replies.Add(text.GetString()!);
                }
                else if (type == "turn.failed")
                {
                    turnError = root.TryGetProperty("error", out var error)
                                && error.TryGetProperty("message", out var message)
                        ? message.GetString()
                        : "turn failed";
                }
                else if (type == "turn.completed"
                         && root.TryGetProperty("usage", out var usageNode)
                         && (!requireMeter || CompleteCodexUsage(usageNode)))
                {
                    var observedModel = root.TryGetProperty("model", out var modelNode)
                        ? modelNode.GetString() : null;
                    var normalized = ProviderUsageNormalization.OpenAi(
                        ReadLong(usageNode, "input_tokens"),
                        ReadLong(usageNode, "cached_input_tokens"));
                    usage = new OrchestratorTokenUsage
                    {
                        Model = string.IsNullOrWhiteSpace(observedModel) ? model : observedModel,
                        InputTokens = SafeInt(normalized.InputTokens),
                        OutputTokens = ReadInt(usageNode, "output_tokens"),
                        ReasoningTokens = usageNode.TryGetProperty("reasoning_output_tokens", out _)
                            ? ReadInt(usageNode, "reasoning_output_tokens")
                            : usageNode.TryGetProperty("output_tokens_details", out var outputDetails)
                                ? ReadInt(outputDetails, "reasoning_output_tokens") : null,
                        CacheReadTokens = SafeInt(normalized.CacheReadTokens),
                        InputIncludesCached = normalized.InputIncludesCached,
                    };
                }
            }
            catch (JsonException)
            {
                // stderr and the process exit remain the authoritative failure
                // envelope when the CLI emits a non-protocol line.
            }
        }

        var success = process.ExitCode == 0 && turnError == null;
        var errorMessage = success
            ? null
            : turnError ?? (string.IsNullOrWhiteSpace(process.StdErr)
                ? $"exitCode={process.ExitCode}"
                : process.StdErr.Trim());
        return new RemoteProjectChatResult(
            success,
            lastMessageOnly ? replies.LastOrDefault() ?? string.Empty : string.Join("\n", replies),
            errorMessage,
            usage,
            providerThreadId);
    }

    // Codex input includes cached reads and has no separate cache-write charge.
    private static bool CompleteCodexUsage(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object
            || !usage.TryGetProperty("input_tokens", out var input) || input.ValueKind != JsonValueKind.Number
            || !input.TryGetInt32(out var inputTokens) || inputTokens < 0
            || !usage.TryGetProperty("cached_input_tokens", out var cached) || cached.ValueKind != JsonValueKind.Number
            || !cached.TryGetInt32(out var cachedTokens) || cachedTokens < 0 || cachedTokens > inputTokens
            || !usage.TryGetProperty("output_tokens", out var output) || output.ValueKind != JsonValueKind.Number)
            return false;
        return output.TryGetInt32(out var outputTokens) && outputTokens >= 0;
    }

    internal static RemoteProjectChatResult ParseClaude(ProcessResult process, string model, bool boundedOutput = false,
        bool requireMeter = false)
    {
        string? reply = null;
        string? error = null;
        OrchestratorTokenUsage? usage = null;
        string? providerThreadId = null;
        foreach (var line in process.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.TryGetProperty("type", out var type)
                    && type.GetString() == "result")
                {
                    providerThreadId = root.TryGetProperty("session_id", out var sessionId)
                        ? sessionId.GetString() : providerThreadId;
                    reply = root.TryGetProperty("result", out var resultText)
                        ? resultText.GetString()
                        : reply;
                    if (root.TryGetProperty("is_error", out var isError)
                        && isError.ValueKind == JsonValueKind.True)
                        error = "Claude reported is_error=true.";
                    if (boundedOutput) error = ClaudeOneShotLimits.GetLimitError(root) ?? error;
                    if (root.TryGetProperty("usage", out var usageNode) && usageNode.ValueKind == JsonValueKind.Object
                        && (!requireMeter || HasCompleteUsage(usageNode)))
                    {
                        var observedModel = root.TryGetProperty("model", out var modelNode)
                            ? modelNode.GetString() : null;
                        usage = new OrchestratorTokenUsage
                        {
                            Model = string.IsNullOrWhiteSpace(observedModel) ? model : observedModel,
                            InputTokens = ReadInt(usageNode, "input_tokens"),
                            OutputTokens = ReadInt(usageNode, "output_tokens"),
                            CacheReadTokens = ReadInt(usageNode, "cache_read_input_tokens"),
                            CacheCreationTokens = ReadInt(usageNode, "cache_creation_input_tokens"),
                            ReasoningTokens = ClaudeOneShotLimits.ReadReasoningTokens(usageNode),
                            InputIncludesCached = false,
                        };
                    }
                }
            }
            catch (JsonException)
            {
                // Protocol traffic can contain non-JSON diagnostic lines.
            }
        }

        var success = process.ExitCode == 0 && error is null && !string.IsNullOrWhiteSpace(reply);
        if (!success && error is null)
        {
            error = string.IsNullOrWhiteSpace(process.StdErr)
                ? $"exitCode={process.ExitCode}"
                : process.StdErr.Trim();
        }
        return new RemoteProjectChatResult(success, reply?.Trim() ?? "", error, usage, providerThreadId);
    }

    internal static RemoteProjectChatResult ParseAgy(ProcessResult process)
    {
        var text = new System.Text.StringBuilder();
        string? reply = null;
        string? error = null;
        string? threadId = null;
        var completed = false;
        foreach (var line in process.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                foreach (var evt in CodingAgentRunner.Adapters.AgyEventAdapter.Map(line, string.Empty))
                {
                    switch (evt)
                    {
                        case CodingAgentRunner.Events.CliRunEvent.OutputDelta delta:
                            text.Append(delta.Text);
                            break;
                        case CodingAgentRunner.Events.CliRunEvent.SessionStarted session:
                            threadId = session.SessionId ?? threadId;
                            break;
                        case CodingAgentRunner.Events.CliRunEvent.TurnCompleted:
                            completed = true;
                            break;
                        case CodingAgentRunner.Events.CliRunEvent.TurnFailed failure:
                            error = failure.Reason;
                            break;
                    }
                }
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (RemoteChatOutputTiming.String(root, "event") == "result"
                    && root.TryGetProperty("result", out var result))
                {
                    reply = RemoteChatOutputTiming.String(result, "response") ?? reply;
                    threadId = RemoteChatOutputTiming.String(result, "conversation_id") ?? threadId;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        }
        reply ??= text.ToString();
        var success = process.ExitCode == 0 && completed && error is null && !string.IsNullOrWhiteSpace(reply);
        return new RemoteProjectChatResult(success, reply, success ? null
            : error ?? (string.IsNullOrWhiteSpace(process.StdErr) ? $"exitCode={process.ExitCode}" : process.StdErr.Trim()),
            null, threadId);
    }

    private static bool HasCompleteUsage(JsonElement usage)
        => new[] { "input_tokens", "output_tokens", "cache_read_input_tokens", "cache_creation_input_tokens" }
            .All(key => usage.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var count) && count >= 0);

    private static int ReadInt(JsonElement node, string property)
        => SafeInt(ReadLong(node, property));

    private static long ReadLong(JsonElement node, string property)
        => node.TryGetProperty(property, out var value) && value.TryGetInt64(out var parsed)
            ? Math.Max(0, parsed)
            : 0;

    private static int SafeInt(long value) => (int)Math.Clamp(value, 0, int.MaxValue);
}

internal sealed class ProjectChatWorkspace
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CheckoutPool> Pools = new();
    private readonly RunnerOptions _options;
    private readonly string _projectId;
    private readonly string _repositoryUrl;
    private readonly string _branch;
    private readonly Action<string> _log;
    private readonly RunnerGitDeadlines _gitDeadlines = RunnerGitDeadlines.FromEnvironment();
    private readonly CheckoutPool _pool;
    private int? _slot;

    public ProjectChatWorkspace(
        RunnerOptions options,
        string projectId,
        string repositoryUrl,
        string branch,
        Action<string> log)
    {
        _options = options;
        _projectId = projectId;
        _repositoryUrl = repositoryUrl;
        _branch = branch;
        _log = log;
        _pool = Pools.GetOrAdd(Path.GetFullPath(ProjectCachePath), _ => new CheckoutPool());
    }

    private string ProjectCachePath => GitWorkspace.CachePathForProject(_options.WorkDir, _projectId);
    private string SharedRepoPath => Path.Combine(ProjectCachePath, "repo");
    // Concurrent turns rent separate checkouts. Reusing an idle checkout keeps
    // disk usage bounded by peak chat concurrency rather than turn count.
    private string RepoPath => Path.Combine(ProjectCachePath, $"project-chat-{_slot}");

    /// <summary>
    /// Fetch and reset the checkout to the project branch. A workspace that already
    /// holds a checkout, such as a chat session's, prepares the same one again.
    /// </summary>
    public async Task<ProjectChatCheckout> PrepareAsync(CancellationToken ct)
    {
        _slot ??= _pool.Rent();
        Directory.CreateDirectory(ProjectCachePath);
        var gate = await GitWorkspace.EnterRepositoryAsync(SharedRepoPath, _gitDeadlines, ct);
        try
        {
            if (!Directory.Exists(Path.Combine(SharedRepoPath, ".git")))
            {
                _log($"project-chat git clone origin -> {SharedRepoPath}");
                await Git(["clone", _repositoryUrl, SharedRepoPath], ProjectCachePath, ct);
            }
            else
            {
                await Git(["remote", "set-url", "origin", _repositoryUrl], SharedRepoPath, ct);
                await Git(["fetch", "origin", "--prune"], SharedRepoPath, ct);
            }

            var remoteRef = $"origin/{_branch}";
            var refCheck = await _gitDeadlines.RunAsync(
                ["rev-parse", "--verify", remoteRef], SharedRepoPath, ct);
            if (!refCheck.Success)
                throw new InvalidOperationException($"Project chat branch '{remoteRef}' does not exist.");

            if (Directory.Exists(RepoPath))
            {
                await Git(["reset", "--hard", remoteRef], RepoPath, ct);
                await Git(["clean", "-fdx"], RepoPath, ct);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RepoPath)!);
                await Git(["worktree", "add", "--detach", RepoPath, remoteRef], SharedRepoPath, ct);
            }

            var head = (await Git(["rev-parse", "HEAD"], RepoPath, ct)).StdOut.Trim();
            return new ProjectChatCheckout(RepoPath, _branch, head);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Release()
    {
        if (_slot is not { } slot) return;
        _slot = null;
        _pool.Return(slot);
    }

    private sealed class CheckoutPool
    {
        private readonly object _gate = new();
        private readonly Stack<int> _idle = new();
        private int _next;

        public int Rent()
        {
            lock (_gate) return _idle.Count > 0 ? _idle.Pop() : ++_next;
        }

        public void Return(int slot)
        {
            lock (_gate) _idle.Push(slot);
        }
    }

    private async Task<ProcessResult> Git(
        IReadOnlyList<string> args,
        string workingDirectory,
        CancellationToken ct)
    {
        var result = await _gitDeadlines.RunAsync(args, workingDirectory, ct);
        if (!result.Success)
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr.Trim()}");
        return result;
    }
}

internal sealed record ProjectChatCheckout(string RepoPath, string Branch, string HeadSha);

internal sealed record RemoteProjectChatResult(
    bool Success,
    string ReplyText,
    string? ErrorMessage,
    OrchestratorTokenUsage? TokenUsage,
    string? ProviderThreadId = null);
