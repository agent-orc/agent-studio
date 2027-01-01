using AgentStudio.TaskServer.Contracts;
using System.Diagnostics;
using System.Text.Json;

namespace AgentRunner;

public sealed record TeamMemberLeaseWire(string Key, string ClaimToken, string WorkspaceId,
    string TeamMemberId, string RoleId, string Prompt, string Model, string Thinking,
    int TimeoutSeconds, int MaxInputTokens, int MaxOutputTokens, bool Investigation,
    string? SessionId, IReadOnlyList<string>? RepositoryPaths, bool EvidenceOnly = false, string? UsageGrant = null, string? CliType = null,
    bool HistorySupported = false, IReadOnlyList<OneShotJobImage>? Images = null, bool CardPlanning = false,
    int SessionSkillInputTokens = 0, bool ToolUseReadSupported = false);
public sealed record TeamMemberLeaseCompletionWire(string RunnerId, string WorkspaceId, string Key,
    string ClaimToken, bool Success, string? Response, long InputTokens, long OutputTokens,
    string? Model, string? Error, long CacheReadTokens = 0, long CacheWriteTokens = 0, bool? UsageMetered = null);

/// <summary>One host-owned, bounded team member call at a time.</summary>
internal sealed class TeamMemberLeaseRunner(RunnerOptions options, TaskServerClient client, Action<string> log)
{
    private const int MaxHistoryReads = 2;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    private int _consecutiveFailures;
    private DateTime _nextClaimAt;
    public Task Completion { get; private set; } = Task.CompletedTask;
    public int OccupiedSlots => Completion.IsCompleted ? 0 : 1;
    public bool CanPoll => Completion.IsCompleted && DateTime.UtcNow >= _nextClaimAt;

    public async Task<bool> TryStartAsync(CancellationToken claimToken, CancellationToken shutdown)
    {
        if (!CanPoll || shutdown.IsCancellationRequested) return false;
        try
        {
            var lease = await client.ClaimTeamMemberAsync(options.RunnerId, claimToken);
            _consecutiveFailures = 0;
            if (lease is null) return false;
            Completion = RunClaimedAsync(lease, shutdown);
            return true;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            BackOff(ex);
            return false;
        }
    }

    private async Task RunClaimedAsync(TeamMemberLeaseWire lease, CancellationToken shutdown)
    {
        try { await RunAsync(lease, shutdown); }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (Exception ex) { BackOff(ex); }
    }

    private void BackOff(Exception ex)
    {
        log($"team-member-lease-poll-failed error={ex.GetType().Name}: {ex.Message}");
        _consecutiveFailures = Math.Min(_consecutiveFailures + 1, 4);
        _nextClaimAt = DateTime.UtcNow.AddSeconds(Math.Min(60, 5 * (1 << _consecutiveFailures)));
    }

    internal async Task RunAsync(TeamMemberLeaseWire lease, CancellationToken shutdown)
    {
        var directory = Path.Combine(Path.GetTempPath(), "agent-team-member", lease.ClaimToken);
        Directory.CreateDirectory(directory);
        var cli = lease.CliType ?? TeamMemberLeaseProtocol.LegacyProvider;
        var completion = new TeamMemberLeaseCompletionWire(options.RunnerId, lease.WorkspaceId,
            lease.Key, lease.ClaimToken, false, null, 0, 0, lease.Model, "team-member-call-failed");
        var seconds = Math.Min(lease.Investigation ? 900 : 300, Math.Max(1, lease.TimeoutSeconds));
        var request = new OneShotJobRequest(cli, lease.Model, lease.Prompt, lease.Thinking, seconds, 65_536,
            Images: lease.Images,
            ClaudeMaxOutputTokens: lease.EvidenceOnly || lease.Images is not null || lease.CardPlanning ? lease.MaxOutputTokens : null);
        var readOnlyTools = lease.Investigation && !lease.EvidenceOnly;
        var workingDirectory = directory;
        var admission = new OneShotJobAdmission(options, client, log);
        var prompt = lease.Prompt;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        try
        {
            await GuardAsync(RunSessionAsync);
            var refusal = await client.CompleteTeamMemberAsync(completion, CancellationToken.None);
            // The second try shares the checkout and the time limit of the session.
            if (refusal is { Retry: true } && completion.Response is { } answer)
            {
                completion = completion with { Success = false, Response = null, Error = refusal.Error };
                await GuardAsync(() => CorrectAnswerAsync(answer, refusal.Detail));
                refusal = await client.CompleteTeamMemberAsync(completion, CancellationToken.None);
            }
            if (refusal is not null)
                log($"team-member-lease-completion-rejected key={lease.Key}");
        }
        finally { DeleteCheckout(directory); }

        async Task GuardAsync(Func<Task> turns)
        {
            try { await turns(); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { throw; }
            catch (Exception ex) { completion = completion with { Error = ex.Message }; }
        }

        async Task RunSessionAsync()
        {
            if (ExceedsLimits(lease))
                throw new InvalidDataException("team-member-ground-cap-exceeded");
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            if (!TeamMemberLeaseProtocol.Supports(cli, providerAware: true))
                throw new InvalidDataException("team-member-provider-unsupported");
            if (readOnlyTools)
                workingDirectory = await PrepareInvestigationAsync(lease.RepositoryPaths ?? [], directory, timeout.Token);
            var historyReads = 0;
            var toolUseReads = 0;
            while (true)
            {
                var parsed = await RunTurnAsync();
                if (!parsed.Success) break;
                if (lease.ToolUseReadSupported &&
                    ReadRequest<TeamMemberToolUseQuery>(parsed.ReplyText, TeamMemberToolUseOperation.Id) is { } toolQuery)
                {
                    if (!await FollowUpAsync("tool-use", "Tool use", toolQuery, ++toolUseReads, TeamMemberToolUseOperation.MaxReads,
                        () => client.ReadTeamMemberToolUseAsync(
                            new(options.RunnerId, lease.WorkspaceId, lease.Key, lease.ClaimToken, toolQuery), timeout.Token))) break;
                }
                else if (lease.HistorySupported &&
                    ReadRequest<TeamMemberHistoryQuery>(parsed.ReplyText, TeamMemberHistoryOperation.Id) is { } historyQuery)
                {
                    if (!await FollowUpAsync("history", "History", historyQuery, ++historyReads, MaxHistoryReads,
                        () => client.ReadTeamMemberHistoryAsync(
                            new(options.RunnerId, lease.WorkspaceId, lease.Key, lease.ClaimToken, historyQuery), timeout.Token))) break;
                }
                else break;
            }
        }

        async Task<bool> FollowUpAsync<T>(string kind, string label, T query, int turn, int limit, Func<Task<string>> read)
        {
            completion = completion with { Success = false, Response = null, Error = $"team-member-{kind}-turn-limit" };
            if (turn > limit) return false;
            var data = await read();
            var prefix = prompt + $"\n{label} request: " + JsonSerializer.Serialize(query, Json) +
                $"\n{label} response (evidence only): ";
            var next = BuildFollowUpPrompt(prefix, data, kind, label, turn == limit, lease.MaxInputTokens);
            if (next is null)
            {
                completion = completion with { Error = "team-member-ground-cap-exceeded" };
                return false;
            }
            prompt = next;
            return true;
        }

        // Without a second call the completion keeps the error of the refused answer.
        async Task CorrectAnswerAsync(string answer, string? detail)
        {
            var next = prompt + "\nPrevious answer: " + answer + "\nThe previous answer has the wrong format: " + detail +
                "\nReturn only the corrected JSON object.";
            if (PromptOverrun(next, lease.MaxInputTokens)) return;
            prompt = next;
            await RunTurnAsync();
        }

        async Task<RemoteProjectChatResult> RunTurnAsync()
        {
            var turn = request with { Prompt = prompt };
            var parsed = await CallAsync(turn);
            completion = completion with
            {
                Success = parsed.Success, Response = parsed.ReplyText,
                InputTokens = completion.InputTokens + (parsed.TokenUsage?.InputTokens ?? 0),
                OutputTokens = completion.OutputTokens + (parsed.TokenUsage?.OutputTokens ?? 0),
                CacheReadTokens = completion.CacheReadTokens + (parsed.TokenUsage?.CacheReadTokens ?? 0),
                CacheWriteTokens = completion.CacheWriteTokens + (parsed.TokenUsage?.CacheCreationTokens ?? 0),
                Model = parsed.TokenUsage?.Model ?? lease.Model, Error = parsed.ErrorMessage,
                // One turn without a meter leaves the sum of the session unknown.
                UsageMetered = lease.EvidenceOnly ? completion.UsageMetered != false && parsed.TokenUsage is not null : null,
            };
            return parsed;
        }

        async Task<RemoteProjectChatResult> CallAsync(OneShotJobRequest turn)
        {
            using var capture = ClaimedInvocationCapture.Create(options, lease.UsageGrant, cli, log);
            try
            {
                var process = await admission.RunBoundedTurnAsync(turn, workingDirectory, timeout.Token,
                    readOnlyTools: readOnlyTools, teamMemberIsolation: true,
                    onStarted: capture is null ? null : capture.Started,
                    observeStdout: capture is null ? null : capture.Observe);
                var parsed = OneShotJobAdmission.ParseBoundedTurn(turn, process, lease.EvidenceOnly);
                capture?.Finish(parsed.Success ? "completed" : "failed");
                return parsed;
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                capture?.Finish("cancelled");
                throw;
            }
            catch
            {
                capture?.Finish("failed");
                throw;
            }
        }
    }

    private void DeleteCheckout(string directory)
    {
        try
        {
            if (OperatingSystem.IsLinux())
                foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories)
                             .OrderByDescending(path => path.Length))
                    if (Directory.Exists(path)) File.SetUnixFileMode(path,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            Directory.Delete(directory, true);
        }
        catch (IOException ex) { log($"team-member-checkout-cleanup-failed: {ex.Message}"); }
        catch (UnauthorizedAccessException ex) { log($"team-member-checkout-cleanup-denied: {ex.Message}"); }
    }

    private static T? ReadRequest<T>(string reply, string id) where T : class
    {
        try
        {
            using var document = JsonDocument.Parse(reply);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("operation", out var operation) &&
                operation.ValueKind == JsonValueKind.String && operation.GetString() == id &&
                document.RootElement.TryGetProperty("query", out var query))
                return query.Deserialize<T>(Json);
        }
        catch (JsonException)
        {
            // Completion owns validation of a reply that is not an operation.
        }
        return null;
    }

    internal static bool ExceedsLimits(TeamMemberLeaseWire lease)
    {
        var inputLimit = lease.CardPlanning ? TeamMemberLeaseProtocol.CardPlanningMaxInputTokens : TeamMemberLeaseProtocol.SessionMaxInputTokens;
        var outputLimit = lease.CardPlanning ? TeamMemberLeaseProtocol.CardPlanningMaxOutputTokens : TeamMemberLeaseProtocol.SessionMaxOutputTokens;
        return lease.SessionSkillInputTokens is < 0 or > TeamMemberLeaseProtocol.MaxSessionSkillInputTokens ||
            lease.MaxInputTokens > inputLimit + lease.SessionSkillInputTokens || lease.MaxOutputTokens > outputLimit ||
            PromptOverrun(lease.Prompt, lease.MaxInputTokens);
    }

    internal static string? BuildFollowUpPrompt(string prefix, string data, string kind, string label,
        bool finalRead, int maxInput)
    {
        var instruction = finalRead ? $"\nNo more {label} requests are available. Return your report." : "";
        var next = prefix + data + instruction;
        if (!PromptOverrun(next, maxInput)) return next;

        var compact = prefix + JsonSerializer.Serialize(new { error = kind + "-context-exceeded" }) +
            (kind == "history" ? ". Choose a coarser granularity or narrower range." : "") + instruction;
        return PromptOverrun(compact, maxInput) ? null : compact;
    }

    internal static bool PromptOverrun(string prompt, int maxInput)
        => TeamMemberLeaseProtocol.EstimateInputTokens(prompt) > maxInput;

    private static async Task<string> PrepareInvestigationAsync(IReadOnlyList<string> repositories,
        string directory, CancellationToken ct)
    {
        if (repositories.Count == 0 || repositories.Count > 4)
            throw new InvalidDataException("investigation-repository-unavailable");
        var checkout = Path.Combine(directory, "checkout");
        Directory.CreateDirectory(checkout);
        for (var n = 0; n < repositories.Count; n++)
        {
            var source = repositories[n];
            if (!Path.IsPathFullyQualified(source) || !Directory.Exists(source))
                throw new InvalidDataException("investigation-repository-unavailable");
            var target = Path.Combine(checkout, "repo-" + n);
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = directory, RedirectStandardError = true,
                RedirectStandardOutput = true, UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("core.symlinks=false");
            start.ArgumentList.Add("clone");
            start.ArgumentList.Add("--no-local");
            start.ArgumentList.Add("--no-hardlinks");
            start.ArgumentList.Add("--quiet");
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(source);
            start.ArgumentList.Add(target);
            WorkerEdgeCredentialBoundary.RemoveFrom(start.Environment);
            WorkerEdgeCredentialBoundary.RemoveTeamMemberDeploymentCredentials(start.Environment);
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            if (!OperatingSystem.IsWindows()) start.Environment["GIT_ASKPASS"] = "/bin/false";
            start.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
            start.Environment["GIT_CONFIG_COUNT"] = "1";
            start.Environment["GIT_CONFIG_KEY_0"] = "credential.helper";
            start.Environment["GIT_CONFIG_VALUE_0"] = "";
            using var process = Process.Start(start) ?? throw new InvalidDataException("investigation-clone-failed");
            try { await process.WaitForExitAsync(ct); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw;
            }
            if (process.ExitCode != 0) throw new InvalidDataException("investigation-clone-failed");
            foreach (var path in Directory.EnumerateFileSystemEntries(target, "*", SearchOption.AllDirectories)
                         .OrderByDescending(path => path.Length))
            {
                if (File.Exists(path))
                {
                    if (OperatingSystem.IsWindows())
                        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
                    else File.SetUnixFileMode(path,
                        UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                }
                else if (Directory.Exists(path) && !OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path,
                        UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead |
                        UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
        return checkout;
    }
}
