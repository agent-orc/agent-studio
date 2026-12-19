using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Management;

internal abstract partial class ProviderSignInFlow<TStart, TStatus, TException>(
    string provider,
    string providerName,
    IProviderSignInAudit audit,
    IProviderRenewalJournal? journal)
    where TStart : class
    where TStatus : class
    where TException : Exception
{
    internal static readonly TimeSpan SessionTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan InstructionTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan TerminalSessionRetention = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly object _startGate = new();

    protected abstract string MissingInstructions { get; }
    protected abstract TException CreateException(int statusCode, string code, string message);
    protected abstract bool AcceptsMethod(string method);
    protected abstract bool AcceptsSignInHost(string host);
    protected abstract TStart? ReadInstructions(SessionState state);
    protected abstract TStatus CreateStatus(string handle, string state, string detail,
        DateTime requestedAt, DateTime expiresAt, DateTime? completedAt);
    protected abstract TransportSession StartTransport(string target, string method,
        ProviderRenewalReceiptDto? reservation, Action<string> onOutput, CancellationToken ct);
    protected abstract Task<string> FinalizePendingAsync(string target, string handle, string method,
        CancellationToken ct);

    protected virtual bool CaptureDeviceCode(SessionState state, string line) => true;

    public async Task<TStart> StartAsync(
        string hostId,
        string? sshTarget,
        string? idempotencyKey,
        string method,
        string? validation,
        string actor,
        CancellationToken cancellationToken)
    {
        if (validation is not null)
            throw CreateException(400, $"invalid-{provider}-sign-in-request", validation);

        var normalizedHost = hostId.Trim();
        var now = DateTime.UtcNow;
        string handle;
        ProviderRenewalReceiptDto? reservation = null;
        try
        {
            reservation = journal is null ? null : await journal.BeginAsync(normalizedHost,
                method, actor, idempotencyKey, cancellationToken);
            handle = reservation?.OperationId ?? provider + "_" + Guid.NewGuid().ToString("N");
        }
        catch (Exception) when (journal is not null)
        {
            throw CreateException(409, $"{provider}-renewal-unavailable",
                "The durable host renewal could not be reserved. Check the credential binding or resume its current operation.");
        }
        if (reservation is not null && reservation.Step != "requested")
        {
            if (_sessions.TryGetValue(handle, out var existing))
            {
                await existing.InstructionsReady.Task.WaitAsync(InstructionTimeout, cancellationToken);
                lock (existing.Gate)
                {
                    if (existing.State == "pending" && ReadInstructions(existing) is { } instructions)
                        return instructions;
                }
            }
            throw CreateException(409, $"{provider}-renewal-resume-required",
                "The durable renewal already started. Read its status before beginning another login.");
        }
        var state = new SessionState(
            handle,
            normalizedHost,
            sshTarget!.Trim(),
            actor,
            now,
            now.Add(SessionTimeout));
        lock (_startGate)
        {
            foreach (var completed in _sessions.Where(pair => IsExpiredTerminal(pair.Value, now)).ToArray())
                _sessions.TryRemove(completed.Key, out _);
            if (_sessions.Values.Any(session => session.HostId == normalizedHost && IsPending(session)))
                throw CreateException(409, $"{provider}-sign-in-active", $"A {providerName} sign-in is already pending for this host.");
            if (!_sessions.TryAdd(state.Handle, state))
                throw CreateException(500, $"{provider}-sign-in-handle-failed", $"The {providerName} sign-in session could not be created.");
        }

        state.Timeout = new CancellationTokenSource(SessionTimeout);
        try
        {
            if (journal is not null)
                await journal.AdvanceAsync(state.Handle, "preflight", cancellationToken);
            state.Transport = StartTransport(state.SshTarget, method, reservation,
                line => CaptureInstructions(state, line), state.Timeout.Token);
            _ = ObserveCompletionAsync(state);

            await state.InstructionsReady.Task.WaitAsync(InstructionTimeout, cancellationToken);
            if (journal is not null)
                await journal.AdvanceAsync(state.Handle, "awaiting-human", cancellationToken);
            lock (state.Gate)
            {
                if (state.State == "pending" && ReadInstructions(state) is { } instructions)
                    return instructions;
                throw CreateException(502, $"{provider}-device-auth-unavailable", state.Detail);
            }
        }
        catch (TimeoutException)
        {
            state.Transport?.Cancel();
            await CompleteAsync(state, "failed", MissingInstructions, "failed");
            throw CreateException(
                502,
                $"{provider}-device-auth-unavailable",
                MissingInstructions);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            state.Transport?.Cancel();
            await CompleteAsync(state, "failed", "The sign-in request was cancelled before instructions were returned.", "cancelled");
            throw;
        }
        catch (TException)
        {
            throw;
        }
        catch (Exception)
        {
            state.Transport?.Cancel();
            await CompleteAsync(state, "failed", "The SSH device-auth process could not be started.", "failed");
            if (state.Transport is null)
            {
                state.Timeout?.Dispose();
                state.Timeout = null;
            }
            throw CreateException(
                502,
                $"{provider}-device-auth-start-failed",
                "The SSH device-auth process could not be started.");
        }
    }

    public TStatus? Get(string hostId, string handle)
    {
        if (!_sessions.TryGetValue(handle, out var session)
            || !string.Equals(session.HostId, hostId, StringComparison.Ordinal)) return null;
        lock (session.Gate)
        {
            return CreateStatus(
                session.Handle,
                session.State,
                session.Detail,
                session.RequestedAt,
                session.ExpiresAt,
                session.CompletedAt);
        }
    }

    public async Task<TStatus?> GetAsync(
        string hostId, string handle, CancellationToken ct, string? sshTarget = null)
    {
        if (journal is null) return Get(hostId, handle);
        var receipt = await journal.GetAsync(handle, ct);
        if (receipt is null || receipt.HostId != hostId || !AcceptsMethod(receipt.Method)) return null;
        if (receipt.Step is "installed" or "recovery-required")
        {
            // After a Studio restart the in-memory session is gone; the polling client
            // supplies the original target. The host ID is never guessed as an SSH alias.
            var target = _sessions.TryGetValue(handle, out var session) ? session.SshTarget
                : sshTarget?.Trim() is { Length: > 0 } supplied && SshTargetPattern().IsMatch(supplied)
                    ? supplied : null;
            if (target is null)
                return CreateStatus(handle, receipt.Step == "recovery-required" ? "failed" : "pending",
                    "Host renewal finalization needs this host's configured SSH target; poll with it to continue.",
                    receipt.UpdatedAt, receipt.Deadline, null);
            string hostResult;
            try { hostResult = await FinalizePendingAsync(target, handle, receipt.Method, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { hostResult = "pending"; }
            if (hostResult is "rollback-restored" or "recovery-required")
            {
                if (receipt.Step != "recovery-required")
                    receipt = await journal.AdvanceAsync(handle, "recovery-required", ct);
                return CreateStatus(handle, "failed", "Host renewal needs recovery before another login can start.",
                    receipt.UpdatedAt, receipt.Deadline, receipt.UpdatedAt);
            }
            else if (hostResult != "verified")
                return CreateStatus(handle, receipt.Step == "recovery-required" ? "failed" : "pending",
                    "Host renewal is awaiting live generation verification from both runner units.",
                    receipt.UpdatedAt, receipt.Deadline, null);
        }
        if (receipt.Step is "installed" or "recovery-required")
            receipt = await journal.TryVerifyAsync(receipt, ct);
        if (receipt.Step == "complete")
        {
            if (_sessions.TryGetValue(handle, out var state))
                await CompleteAsync(state, "completed", $"{providerName} renewal passed both runner real-request checks.", "completed");
            return CreateStatus(handle, "completed", $"{providerName} renewal passed both runner real-request checks.",
                receipt.UpdatedAt, receipt.Deadline, receipt.UpdatedAt);
        }
        if (receipt.Step is "cancelled" or "failed" or "recovery-required")
            return CreateStatus(handle, "failed", receipt.Step == "recovery-required"
                ? "Host renewal needs recovery before another login can start."
                : "Host renewal ended before verification.", receipt.UpdatedAt,
                receipt.Deadline, receipt.UpdatedAt);
        return Get(hostId, handle) ?? CreateStatus(handle, "pending",
            "Host renewal is awaiting a generation-matched real request from both runner units.",
            receipt.UpdatedAt, receipt.Deadline, null);
    }

    public async Task<TStatus?> CancelAsync(
        string hostId, string handle, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(handle, out var state) || state.HostId != hostId)
            return await GetAsync(hostId, handle, ct);
        state.Transport?.Cancel();
        if (journal is not null) await TryMarkRecoveryAsync(handle);
        await CompleteAsync(state, "failed", $"{providerName} sign-in was cancelled; host recovery may be required.", "cancelled");
        return await GetAsync(hostId, handle, ct);
    }

    internal static string? ValidateTarget(string hostId, string? sshTarget)
    {
        if (string.IsNullOrWhiteSpace(hostId) || !RunnerIdPattern().IsMatch(hostId.Trim()))
            return "Host identity is required and may contain letters, numbers, dots, underscores, and hyphens.";
        if (string.IsNullOrWhiteSpace(sshTarget) || !SshTargetPattern().IsMatch(sshTarget.Trim()))
            return "SSH target must be a configured alias or user@host without shell characters.";
        return null;
    }

    private void CaptureInstructions(SessionState state, string rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine)) return;
        var line = AnsiEscapePattern().Replace(rawLine, string.Empty).Trim();
        lock (state.Gate)
        {
            if (state.State != "pending") return;
            var urlMatch = HttpsUrlPattern().Match(line);
            if (urlMatch.Success
                && Uri.TryCreate(urlMatch.Value.TrimEnd('.', ',', ')', ']'), UriKind.Absolute, out var uri)
                && AcceptsSignInHost(uri.Host))
                state.VerificationUrl = uri.ToString();

            var deviceCodeReady = CaptureDeviceCode(state, line);
            if (state.VerificationUrl is not null && deviceCodeReady)
                state.InstructionsReady.TrySetResult();
        }
    }

    private async Task ObserveCompletionAsync(SessionState state)
    {
        try
        {
            var result = await state.Transport!.Observe().ConfigureAwait(false);
            if (result.ExitCode == 0 && (result.LoginStatusVerified || result.InstallationPending))
            {
                if (journal is not null)
                {
                    await journal.AdvanceAsync(state.Handle, "staged", CancellationToken.None);
                    await journal.AdvanceAsync(state.Handle, "installed", CancellationToken.None);
                    lock (state.Gate)
                        state.Detail = $"{providerName} installed the host credential. Waiting for real requests from both runner units.";
                    return;
                }
                var detail = result.RestartedServices.Count > 0
                    ? $"{providerName} sign-in completed. Runner services restarted and a fresh provider probe is expected."
                    : $"{providerName} sign-in completed. Waiting for the runner's next provider probe.";
                await CompleteAsync(state, "completed", detail, "completed").ConfigureAwait(false);
            }
            else
            {
                if (journal is not null)
                    await journal.AdvanceAsync(state.Handle, "recovery-required", CancellationToken.None);
                await CompleteAsync(
                    state,
                    "failed",
                    $"{providerName} sign-in did not complete or login status could not be verified.",
                    "failed").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (state.Timeout?.IsCancellationRequested == true)
        {
            if (journal is not null)
                await TryMarkRecoveryAsync(state.Handle);
            await CompleteAsync(state, "failed", $"{providerName} sign-in timed out after 15 minutes.", "timeout").ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (journal is not null)
                await TryMarkRecoveryAsync(state.Handle);
            await CompleteAsync(state, "failed", $"The remote {providerName} sign-in process failed.", "failed").ConfigureAwait(false);
        }
        finally
        {
            state.Timeout?.Dispose();
            state.Timeout = null;
        }
    }

    private async Task TryMarkRecoveryAsync(string handle)
    {
        try { await journal!.AdvanceAsync(handle, "recovery-required", CancellationToken.None); }
        catch (Exception exception)
        {
            SilentCatch.Note(exception, $"{providerName} renewal recovery receipt unavailable; binding remains fenced");
        }
    }

    private async Task CompleteAsync(SessionState state, string terminalState, string detail, string auditOutcome)
    {
        string actor;
        lock (state.Gate)
        {
            if (state.State != "pending") return;
            state.State = terminalState;
            state.Detail = detail;
            state.CompletedAt = DateTime.UtcNow;
            state.VerificationUrl = null;
            state.UserCode = null;
            state.Transport = null;
            state.InstructionsReady.TrySetResult();
            actor = state.Actor;
            state.Actor = "";
        }
        await audit.WriteAsync(new ProviderSignInAuditEvent(
            state.HostId, provider, actor, auditOutcome)).ConfigureAwait(false);
    }

    private static bool IsPending(SessionState state)
    {
        lock (state.Gate) return state.State == "pending";
    }

    private static bool IsExpiredTerminal(SessionState state, DateTime now)
    {
        lock (state.Gate)
            return state.CompletedAt is { } completedAt && now - completedAt >= TerminalSessionRetention;
    }

    [GeneratedRegex(@"^([A-Za-z0-9][A-Za-z0-9._-]*@)?[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex SshTargetPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex RunnerIdPattern();

    [GeneratedRegex(@"https://[^\s<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex HttpsUrlPattern();

    [GeneratedRegex(@"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])")]
    private static partial Regex AnsiEscapePattern();

    protected sealed record TransportCompletion(int ExitCode, bool LoginStatusVerified,
        IReadOnlyList<string> RestartedServices, bool InstallationPending);

    protected sealed record TransportSession(Func<Task<TransportCompletion>> Observe, Action Cancel);

    protected sealed class SessionState(
        string handle,
        string hostId,
        string sshTarget,
        string actor,
        DateTime requestedAt,
        DateTime expiresAt)
    {
        public object Gate { get; } = new();
        public string Handle { get; } = handle;
        public string HostId { get; } = hostId;
        public string SshTarget { get; } = sshTarget;
        public string Actor { get; set; } = actor;
        public DateTime RequestedAt { get; } = requestedAt;
        public DateTime ExpiresAt { get; } = expiresAt;
        public string State { get; set; } = "pending";
        public string Detail { get; set; } = "Waiting for browser sign-in.";
        public string? VerificationUrl { get; set; }
        public string? UserCode { get; set; }
        public DateTime? CompletedAt { get; set; }
        public CancellationTokenSource? Timeout { get; set; }
        public TransportSession? Transport { get; set; }
        public TaskCompletionSource InstructionsReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
