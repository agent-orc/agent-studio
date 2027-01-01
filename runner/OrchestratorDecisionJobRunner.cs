using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Polls the installation authority for admitted decision jobs. The host
/// runs one bounded read-only turn at a time using its own provider login.
/// </summary>
internal sealed class OrchestratorDecisionJobAdmission
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private readonly Func<CancellationToken, Task<OrchestratorDecisionJobClaimResponse>> _claim;
    private readonly Func<OrchestratorDecisionJobWork, CancellationToken, Task<int>> _execute;
    private readonly Action<string> _log;
    private readonly PostMergeContainer? _container;

    public OrchestratorDecisionJobAdmission(RunnerOptions options, TaskServerClient client, Action<string> log)
        : this(
            async ct =>
            {
                if (client.UsesDurableTaskServer) return new(DecisionJobClaimStatuses.Empty);
                var response = await client.ClaimOrchestratorDecisionJobAsync(new(
                    options.RunnerId, options.RunnerName, client.RunnerInstanceId,
                    HostQuotaIdentity.Observe("codex"), HostQuotaIdentity.Observe("claude")), ct);
                if (response.ModelDemands is { Count: > 0 } demands)
                {
                    var probe = RunnerModelAcceptanceProbe.Shared;
                    probe.UseConfiguredModels(probe.ConfiguredModels
                        .Select(route => new ConfiguredModelRouteDto(route.Provider, route.Model)).Concat(demands));
                }
                return response;
            },
            (work, ct) => new OrchestratorDecisionJobRunner(options, client, log).RunAsync(work, ct),
            log) => _container = options.CheckContainer;

    internal OrchestratorDecisionJobAdmission(
        Func<CancellationToken, Task<OrchestratorDecisionJobClaimResponse>> claim,
        Func<OrchestratorDecisionJobWork, CancellationToken, Task<int>> execute,
        Action<string> log)
    {
        _claim = claim;
        _execute = execute;
        _log = log;
    }

    public async Task PollAsync(CancellationToken shutdown)
    {
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                if (!await PollOnceAsync(shutdown))
                    await Task.Delay(PollInterval, shutdown);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log($"orchestrator-decision-poll-failed error={ex.GetType().Name}: {ex.Message}");
                try { await Task.Delay(PollInterval, shutdown); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>True when a job was claimed and executed.</summary>
    internal async Task<bool> PollOnceAsync(CancellationToken shutdown)
    {
        using var admission = _container?.TryClaimCoding();
        if (_container is not null && admission is null) return false;
        var claim = await _claim(shutdown);
        if (claim.Status != DecisionJobClaimStatuses.Claimed || claim.Work is null) return false;
        _log($"claimed orchestrator decision job {claim.Work.JobId} cli={claim.Work.Cli} model={claim.Work.Model}");
        var exitCode = await _execute(claim.Work, shutdown);
        _log($"orchestrator decision job {claim.Work.JobId} completed with exit code {exitCode}");
        return true;
    }
}

/// <summary>Runs one claimed decision job in an empty read-only working directory.</summary>
internal sealed class OrchestratorDecisionJobRunner(RunnerOptions options, TaskServerClient client, Action<string> log,
    Func<string, ProviderAccountObservation>? observeAccount = null)
{
    public async Task<int> RunAsync(OrchestratorDecisionJobWork work, CancellationToken shutdown)
    {
        var startedAt = DateTime.UtcNow;
        var cli = work.Cli;
        var refusal = cli is not ("claude" or "codex") || string.IsNullOrWhiteSpace(work.Model)
            || string.IsNullOrWhiteSpace(work.CredentialGeneration)
            || (observeAccount?.Invoke(cli) ?? HostQuotaIdentity.Observe(cli)).Generation != work.CredentialGeneration
            ? "decision admission is missing or the provider credential changed"
            : PromptOverrunReason(work);
        if (refusal is not null)
        {
            log($"orchestrator-decision-refused job={work.JobId} reason={refusal}");
            return await CompleteAsync(work, Failure(work, options.RunnerId, startedAt, refusal, transport: false),
                shutdown);
        }
        // The model reads the frozen grounds in its prompt from an empty directory.
        var workingDirectory = Path.Combine(Path.GetTempPath(), "agent-decision", work.JobId);
        Directory.CreateDirectory(workingDirectory);
        OrchestratorDecisionJobCompletion completion;
        using var capture = ClaimedInvocationCapture.Create(options, work.UsageGrant, cli, log);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, work.TimeoutSeconds)));
            var process = await ReadOnlyCarTurn.RunAsync(options, work.JobId, cli, work.Prompt,
                workingDirectory, work.Model, work.ThinkingLevel, "agent-decision-car",
                "orchestrator-decision", null, log, timeout.Token, shutdown,
                work.MaxOutputTokens > 0 ? work.MaxOutputTokens : null,
                work.MaxInputTokens > 0 ? work.MaxInputTokens : null, capture: capture);
            var parsed = cli == "claude"
                ? RemoteProjectChatRunner.ParseClaude(process, work.Model)
                : RemoteProjectChatRunner.ParseCodex(process, work.Model, lastMessageOnly: true);
            completion = Completion(work, options.RunnerId, cli, parsed, startedAt, DateTime.UtcNow) with
            {
                Cause = ProviderOutagePolicy.ForCall(parsed.Success, parsed.ReplyText, cli, process.ExitCode,
                    process.StdOut, process.StdErr),
            };
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            capture?.Finish("cancelled");
            throw;
        }
        catch (OperationCanceledException)
        {
            completion = Failure(work, options.RunnerId, startedAt,
                $"decision call exceeded {work.TimeoutSeconds} s", transport: false) with
                { Cause = ProviderCallCauses.TimedOut };
        }
        catch (Exception ex)
        {
            log($"orchestrator-decision-failed job={work.JobId} error={ex.GetType().Name}: {ex.Message}");
            completion = Failure(work, options.RunnerId, startedAt, ex.Message, transport: true) with
                // Thrown by this host. The provider's own errors are in the process output.
                { Cause = ProviderCallCauses.Unknown };
        }
        finally
        {
            DeleteWorkingDirectory(workingDirectory);
        }
        capture?.Finish(completion.Success ? "completed" : "failed");
        return await CompleteAsync(work, completion, shutdown);
    }

    /// <summary>
    /// The prompt alone must fit the input envelope the job was admitted with,
    /// using a conservative estimate with space for CLI framing. Dense
    /// punctuation can tokenize nearly one character per token.
    /// </summary>
    internal static string? PromptOverrunReason(OrchestratorDecisionJobWork work)
    {
        if (work.MaxInputTokens <= 0) return null;
        var bytes = System.Text.Encoding.UTF8.GetByteCount(work.Prompt);
        var denseCharacters = work.Prompt.Count(character => !char.IsLetterOrDigit(character));
        var estimated = Math.Max((bytes + 1) / 2, denseCharacters);
        estimated += Math.Max(256, estimated / 5);
        return estimated > work.MaxInputTokens
            ? $"call-token-cap-exceeded: prompt estimate {estimated} input tokens against {work.MaxInputTokens}"
            : null;
    }

    private void DeleteWorkingDirectory(string workingDirectory)
    {
        try { Directory.Delete(workingDirectory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"orchestrator-decision-cleanup-failed path={workingDirectory} error={ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The CLI session or thread id identifies the provider call, so a repeated
    /// report of the same turn cannot count twice. A failure without any usage
    /// frame never reached a model response and counts as a transport failure.
    /// </summary>
    internal static OrchestratorDecisionJobCompletion Completion(OrchestratorDecisionJobWork work,
        string runnerId, string cli, RemoteProjectChatResult parsed, DateTime startedAt, DateTime endedAt)
    {
        var usage = parsed.TokenUsage;
        IReadOnlyList<DecisionUsageFrameV1> frames = usage is null ? [] :
        [
            new DecisionUsageFrameV1(
                parsed.ProviderThreadId is { Length: > 0 } thread ? $"{cli}:{thread}" : $"decision-job:{work.JobId}",
                usage.Model ?? work.Model, usage.InputTokens, usage.CacheReadTokens, usage.CacheCreationTokens,
                usage.OutputTokens, InputIncludesCached: false),
        ];
        return new(work.JobId, work.ClaimToken, runnerId, parsed.Success, parsed.ReplyText,
            usage?.Model ?? work.Model, frames, startedAt, endedAt, parsed.ErrorMessage,
            TransportFailure: !parsed.Success && usage is null);
    }

    private static OrchestratorDecisionJobCompletion Failure(OrchestratorDecisionJobWork work, string runnerId,
        DateTime startedAt, string error, bool transport)
        => new(work.JobId, work.ClaimToken, runnerId, false, null, work.Model, [], startedAt, DateTime.UtcNow,
            error, transport);

    private async Task<int> CompleteAsync(OrchestratorDecisionJobWork work,
        OrchestratorDecisionJobCompletion completion, CancellationToken ct)
    {
        if (!await client.CompleteOrchestratorDecisionJobAsync(completion, ct))
        {
            log($"orchestrator-decision-completion-rejected job={work.JobId} reason=stale-claim");
            return 3;
        }
        return completion.Success ? 0 : 1;
    }
}
