using AgentStudio.CliHosting;
using System.Text;
using System.Diagnostics;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed class OneShotJobAdmission(RunnerOptions options, TaskServerClient client, Action<string> log,
    Func<TimeSpan, CancellationToken, Task>? delay = null, OneShotClaimRouteObservation? route = null,
    Func<DateTime>? clock = null, ProviderProcessAdmission? processAdmission = null)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RouteBackoff = TimeSpan.FromMinutes(5);
    private readonly OneShotClaimRouteObservation _route = route ?? new();
    private readonly OneShotUsageOutbox outbox = new(options.StateDir, options.RunnerId, log);
    private DateTimeOffset nextUsageFlush;

    private Task WaitAsync(TimeSpan interval, CancellationToken cancellationToken)
        => delay is null ? Task.Delay(interval, cancellationToken) : delay(interval, cancellationToken);

    public async Task PollAsync(CancellationToken shutdown)
    {
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                await FlushUsageAsync(shutdown);
                if (options.HostAdapter && HostRoleDrainControl.ReadRequest(options.StateDir, options.Role) is { } drain)
                {
                    if (!drain.Standby) return;
                    await WaitAsync(PollInterval, shutdown);
                    continue;
                }
                using var admission = options.CheckContainer?.TryClaimCoding();
                if (options.CheckContainer is not null && admission is null)
                {
                    await WaitAsync(PollInterval, shutdown);
                    continue;
                }
                var work = await client.ClaimOneShotJobAsync(options.RunnerId, shutdown);
                if (_route.Clear()) log("one-shot-job-poll-restored");
                if (work is null)
                {
                    admission?.Dispose();
                    await WaitAsync(PollInterval, shutdown);
                    continue;
                }
                await ExecuteAsync(work, shutdown);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                var condition = OneShotClaimRouteObservation.Classify(ex);
                var entered = condition is not null && _route.Observe(condition,
                    ex is TaskServerException serverError ? serverError.StatusCode : 200,
                    ex.Message, RouteBackoff, (clock ?? (() => DateTime.UtcNow))());
                if (condition is null || entered)
                    log($"one-shot-job-poll-failed error={ex.GetType().Name}: {ex.Message}"
                        + (entered ? $" condition={condition} backoff={(int)RouteBackoff.TotalSeconds}s" : string.Empty));
                try { await WaitAsync(condition is null ? PollInterval : RouteBackoff, shutdown); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task FlushUsageAsync(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow < nextUsageFlush) return;
        try { await outbox.FlushAsync(client, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is HttpRequestException or TaskServerException
            or IOException or OperationCanceledException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
            or JsonException))
        {
            nextUsageFlush = DateTimeOffset.UtcNow.AddSeconds(30);
            log($"one-shot model-call usage delivery will retry ({ex.GetType().Name})");
        }
    }

    private async Task ExecuteAsync(OneShotJobWork work, CancellationToken shutdown)
    {
        var request = work.Request;
        var directory = Path.Combine(Path.GetTempPath(), "agent-one-shot", work.JobId);
        Directory.CreateDirectory(directory);
        OneShotJobCompletion completion;
        var capture = work.CaptureUsage ? new ModelUsageCapture(request.Cli) : null;
        using var claimedCapture = ClaimedInvocationCapture.Create(options, work.UsageGrant, request.Cli, log);
        var started = false;
        var registered = false;
        var captureGate = new object();
        var finalized = false;
        OneShotLedgerDelivery Evidence(string outcome)
        {
            var (turn, responses) = capture?.Snapshot() ?? (null, []);
            return new(options.RunnerId, client.RunnerInstanceId, work.JobId, work.ClaimToken,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), outcome, started, turn, responses);
        }

        bool Persist(OneShotLedgerDelivery delivery)
        {
            try { outbox.Save(delivery); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                log($"one-shot model-call coverage gap job={work.JobId} error={ex.GetType().Name}");
                return false;
            }
        }
        void Observe(ReadOnlyMemory<byte> line)
        {
            lock (captureGate)
            {
                if (!finalized && capture!.ReadLine(line))
                    Persist(Evidence("interrupted"));
            }
        }

        void FinalizeUsage(string outcome)
        {
            if (!work.CaptureUsage) return;
            lock (captureGate)
            {
                finalized = true;
                if (registered || started) Persist(Evidence(outcome));
            }
        }

        try
        {
            if (Encoding.UTF8.GetByteCount(request.Prompt) > 220_000
                || request.TimeoutSeconds is < 1 or > 300
                || request.MaxOutputBytes is < 1 or > 65_536
                || request.ClaudeMaxOutputTokens is < 1 or > 32_768
                || request.ClaudeMaxOutputTokens != null && request.Cli != "claude"
                || request.Images is { Count: > 4 }
                || (request.Images?.Sum(image => (long)image.Base64.Length) ?? 0) > 5_600_000)
                throw new InvalidDataException("one-shot job exceeds its bounded request envelope");
            var heavy = request.Heavy || SelectionConsumers.IsReview(request.Ledger?.Consumer);
            var waited = false;
            async Task UpdateCapacityAsync(string? reason, CancellationToken ct)
            {
                if (!await client.UpdateOneShotJobCapacityAsync(new(options.RunnerId, client.RunnerInstanceId,
                        work.JobId, work.ClaimToken, reason), ct))
                    throw new InvalidOperationException("One-shot capacity update rejected by claim authority.");
            }
            using var admission = heavy
                ? await (processAdmission ?? ProviderProcessAdmission.ForHost(log: log)).AcquireAsync(request.Cli, true,
                    reason => { waited = true; log($"one-shot-job-capacity-wait job={work.JobId} reason={reason}"); },
                    shutdown, (reason, ct) => UpdateCapacityAsync(reason, ct))
                : null;
            if (waited) await UpdateCapacityAsync(null, shutdown);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            timeout.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
            registered = work.CaptureUsage && Persist(Evidence("interrupted"));
            var process = await RunBoundedTurnAsync(request, directory, timeout.Token,
                onStarted: () => { started = true; claimedCapture?.Started(); },
                observeStdout: capture is not null ? Observe : claimedCapture is null ? null : claimedCapture.Observe,
                reservedAdmission: admission);
            var parsed = request.Cli == "claude"
                ? RemoteProjectChatRunner.ParseClaude(process, request.Model, request.ClaudeMaxOutputTokens != null)
                : RemoteProjectChatRunner.ParseCodex(process, request.Model, lastMessageOnly: true);
            var text = parsed.ReplyText;
            var tooLarge = Encoding.UTF8.GetByteCount(text ?? string.Empty) > request.MaxOutputBytes;
            var usage = parsed.TokenUsage;
            completion = new(options.RunnerId, client.RunnerInstanceId, work.JobId, work.ClaimToken,
                parsed.Success && !tooLarge, tooLarge ? null : text,
                tooLarge ? OneShotJobErrors.OutputByteLimit : parsed.ErrorMessage,
                usage is null ? null : new(usage.InputTokens, usage.OutputTokens,
                    usage.CacheReadTokens, usage.CacheCreationTokens, usage.Model, usage.ReasoningTokens),
                tooLarge ? ProviderCallCauses.OutputLimitReached : ProviderOutagePolicy.ForCall(parsed.Success, text,
                    request.Cli, process.ExitCode, process.StdOut, process.StdErr));
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            claimedCapture?.Finish("cancelled");
            FinalizeUsage("cancelled");
            throw;
        }
        catch (OperationCanceledException)
        {
            completion = new(options.RunnerId, client.RunnerInstanceId, work.JobId, work.ClaimToken, false, null,
                $"one-shot job timed out after {request.TimeoutSeconds} seconds", null,
                ProviderCallCauses.TimedOut);
        }
        catch (Exception ex)
        {
            completion = new(options.RunnerId, client.RunnerInstanceId, work.JobId, work.ClaimToken, false, null, ex.Message, null,
                // Thrown by this host or the claim authority. The provider's own errors are in the process output.
                ex.Message == OneShotJobErrors.RawOutputByteLimit
                    ? ProviderCallCauses.OutputLimitReached : ProviderCallCauses.Unknown);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { log($"one-shot-job-cleanup-failed job={work.JobId} error={ex.Message}"); }
        }
        var outcome = completion.Success ? "completed" : "failed";
        claimedCapture?.Finish(outcome);
        FinalizeUsage(outcome);
        if (!await client.CompleteOneShotJobAsync(completion, CancellationToken.None))
            log($"one-shot-job-completion-rejected job={work.JobId}");
    }

    internal static RemoteProjectChatResult ParseBoundedTurn(OneShotJobRequest request, ProcessResult process,
        bool evidenceOnly)
        => request.Cli == "claude"
            ? RemoteProjectChatRunner.ParseClaude(process, request.Model,
                boundedOutput: evidenceOnly, requireMeter: evidenceOnly)
            : RemoteProjectChatRunner.ParseCodex(process, request.Model, requireMeter: evidenceOnly,
                lastMessageOnly: true);

    internal async Task<ProcessResult> RunBoundedTurnAsync(OneShotJobRequest request, string directory,
        CancellationToken ct, bool readOnlyTools = false, bool teamMemberIsolation = false,
        Action? onStarted = null, Action<ReadOnlyMemory<byte>>? observeStdout = null,
        ProviderProcessLease? reservedAdmission = null)
    {
        var heavy = request.Heavy || SelectionConsumers.IsReview(request.Ledger?.Consumer);
        using var admission = reservedAdmission is null
            ? await (processAdmission ?? ProviderProcessAdmission.ForHost(log: log)).AcquireAsync(request.Cli, heavy,
                heavy ? reason => log($"one-shot-job-capacity-wait reason={reason}") : null, ct)
            : null;
        var start = new ProcessStartInfo
        {
            FileName = request.Cli == "claude" ? options.ClaudeCliBin : options.CodexCliBin,
            WorkingDirectory = directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (request.Cli == "codex" && (reservedAdmission ?? admission)?.SourceHome is { } sourceHome)
            start.Environment["CODEX_HOME"] = sourceHome;
        var effortEnvironment = new Dictionary<string, string>();
        CarWorkerExecution.ApplyThinkingEnvironment(effortEnvironment, request.Cli, request.Model, request.ThinkingLevel);
        foreach (var pair in effortEnvironment) start.Environment[pair.Key] = pair.Value;
        WorkerEdgeCredentialBoundary.RemoveFrom(start.Environment);
        if (teamMemberIsolation)
            WorkerEdgeCredentialBoundary.RemoveTeamMemberDeploymentCredentials(start.Environment);
        if (request.Cli == "claude")
        {
            if (teamMemberIsolation) start.ArgumentList.Add("--restricted");
            ClaudeOneShotLimits.Apply(start.Environment, start.ArgumentList, request.ClaudeMaxOutputTokens);
            foreach (var arg in new[] { "-p", "--output-format", "stream-json", "--input-format",
                         "stream-json", "--verbose", "--model", request.Model,
                         "--tools", readOnlyTools ? "Read,Glob,Grep" : "", "--strict-mcp-config", "--mcp-config", "{\"mcpServers\":{}}" })
                start.ArgumentList.Add(arg);
        }
        else
        {
            foreach (var arg in new[] { "exec", "--experimental-json", "--skip-git-repo-check", "-m", request.Model })
                start.ArgumentList.Add(arg);
            if (teamMemberIsolation)
            {
                var root = JsonSerializer.Serialize(directory);
                foreach (var arg in new[] { "--strict-config", "--ignore-user-config", "--ignore-rules", "--ephemeral",
                             "--disable", "hooks", "--disable", "plugins", "-c", "approval_policy=\"never\"",
                             "-c", "web_search=\"disabled\"", "-c", "mcp_servers={}",
                             "-c", "shell_environment_policy.inherit=\"none\"",
                             "-c", "default_permissions=\"studio-team-member\"",
                             "-c", $"permissions.studio-team-member.filesystem={{\":minimal\"=\"read\", {root}=\"read\"}}",
                             "-c", "permissions.studio-team-member.network.enabled=false" })
                    start.ArgumentList.Add(arg);
                if (!readOnlyTools)
                {
                    start.ArgumentList.Add("--disable");
                    start.ArgumentList.Add("shell_tool");
                }
            }
            else
            {
                start.ArgumentList.Add("--sandbox");
                start.ArgumentList.Add("read-only");
            }
            var index = 0;
            foreach (var image in request.Images ?? [])
            {
                var suffix = image.MediaType switch
                {
                    "image/jpeg" => ".jpg", "image/webp" => ".webp", "image/gif" => ".gif", _ => ".png",
                };
                var path = Path.Combine(directory, $"image-{++index}{suffix}");
                await File.WriteAllBytesAsync(path, Convert.FromBase64String(image.Base64), ct);
                start.ArgumentList.Add("--image");
                start.ArgumentList.Add(path);
            }
        }
        foreach (var flag in CodingAgentRunner.Model.CliReasoningFlags.For(
                     request.Cli, request.Model, request.ThinkingLevel))
            start.ArgumentList.Add(flag);
        if (request.Cli == "codex") start.ArgumentList.Add("-");
        var lease = reservedAdmission ?? admission;
        var credential = lease?.CaptureCodexCredential();
        var result = await RunProcessAsync(start, request, onStarted, observeStdout, ct);
        if (credential?.ShouldRetry(result.ExitCode, result.StdOut, result.StdErr, true, log) != true) return result;
        ct.ThrowIfCancellationRequested();
        credential = lease!.CaptureCodexCredential();
        result = await RunProcessAsync(start, request, onStarted, observeStdout, ct);
        credential?.ShouldRetry(result.ExitCode, result.StdOut, result.StdErr, false, log);
        return result;
    }

    private static async Task<ProcessResult> RunProcessAsync(ProcessStartInfo start, OneShotJobRequest request,
        Action? onStarted, Action<ReadOnlyMemory<byte>>? observeStdout, CancellationToken ct)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Provider CLI did not start.");
        onStarted?.Invoke();
        try
        {
            var outputExceeded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rawBudget = new RawOutputBudget(Math.Min(262_144, request.MaxOutputBytes * 4));
            var stdout = ReadBoundedAsync(process.StandardOutput.BaseStream,
                rawBudget, process, outputExceeded, ct, observe: observeStdout);
            var stderr = ReadBoundedAsync(process.StandardError.BaseStream,
                rawBudget, process, outputExceeded, ct, 8_192);
            var input = request.Cli == "claude" ? ClaudeImageEnvelope(request) : request.Prompt;
            // A large prompt can fill the child's stdin pipe while it writes
            // its response. Schedule the writer independently so the output
            // cap remains observable even if writing blocks synchronously.
            var write = Task.Run(() => WriteInputAsync(process.StandardInput, input, ct), ct);
            var all = Task.WhenAll(write, process.WaitForExitAsync(ct), stdout, stderr);
            if (ReferenceEquals(await Task.WhenAny(all, outputExceeded.Task), outputExceeded.Task))
                throw new InvalidDataException(OneShotJobErrors.RawOutputByteLimit);
            try { await all; }
            catch (Exception) when (outputExceeded.Task.IsCompleted)
            {
                throw new InvalidDataException(OneShotJobErrors.RawOutputByteLimit);
            }
            return new ProcessResult(process.ExitCode, stdout.Result, stderr.Result);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
    }

    private static async Task WriteInputAsync(StreamWriter writer, string input, CancellationToken ct)
    {
        await writer.WriteAsync(input.AsMemory(), ct);
        writer.Close();
    }

    private static string ClaudeImageEnvelope(OneShotJobRequest request)
    {
        var content = new List<object> { new { type = "text", text = request.Prompt } };
        foreach (var image in request.Images ?? [])
            content.Add(new { type = "image", source = new { type = "base64",
                media_type = image.MediaType, data = image.Base64 } });
        return JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content } }) + "\n";
    }

    private sealed class RawOutputBudget(int maxBytes)
    {
        private long _bytes;
        public bool TryAdd(int count) => Interlocked.Add(ref _bytes, count) <= maxBytes;
    }

    private static async Task<string> ReadBoundedAsync(Stream stream, RawOutputBudget budget,
        Process process, TaskCompletionSource outputExceeded, CancellationToken ct, int? streamCap = null,
        Action<ReadOnlyMemory<byte>>? observe = null)
    {
        var buffer = new byte[4096];
        using var result = new MemoryStream();
        var observed = 0;
        var scanned = 0;
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(), ct);
            if (count == 0) break;
            if (!budget.TryAdd(count) || streamCap is { } cap && result.Length + count > cap)
            {
                outputExceeded.TrySetResult();
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                throw new InvalidDataException(OneShotJobErrors.RawOutputByteLimit);
            }
            result.Write(buffer, 0, count);
            if (observe is not null)
            {
                var bytes = result.GetBuffer();
                for (; scanned < result.Length; scanned++)
                {
                    if (bytes[scanned] != (byte)'\n') continue;
                    observe(bytes.AsMemory(observed, scanned - observed));
                    observed = scanned + 1;
                }
            }
        }
        if (observe is not null && observed < result.Length)
            observe(result.GetBuffer().AsMemory(observed, (int)result.Length - observed));
        return Encoding.UTF8.GetString(result.GetBuffer(), 0, (int)result.Length);
    }
}
