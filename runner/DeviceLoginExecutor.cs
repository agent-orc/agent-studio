using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.CliHosting;

namespace AgentRunner;

/// <summary>
/// Runs an operator-initiated device sign-in in this service account's own CLI home. This is
/// the runner's only provider sign-in process boundary: <c>codex login --device-auth</c> and
/// <c>claude setup-token</c>. Child output is parsed for the verification URL, the one-time code
/// and the Claude setup token, and is never logged. Codex gets a closed stdin, so it never reads
/// the daemon's. Headless <c>claude setup-token</c> waits for the authorization code of its callback
/// page and reads it only from a terminal, so it runs in a pseudo-terminal that receives nothing
/// but the code the Owner pasted in Studio, typed once (AGT-3243). A CLI that is still running
/// <see cref="CodeAcceptanceTimeout"/> after the code counts as a rejected code and is stopped.
/// Success requires a changed credential file and a real provider probe.
/// Cancellation (Studio cancel, session timeout, runner shutdown) or a failed instruction
/// publish stops the process tree, and no Claude token is accepted afterwards.
/// </summary>
public sealed partial class DeviceLoginExecutor(
    string binary = "codex", string? credentialFile = null,
    Func<CancellationToken, Task<bool>>? probe = null, TimeProvider? clock = null,
    string provider = "codex", ProviderAuthProbe? authProbe = null,
    Func<CancellationToken, Task<bool>>? sessionRunning = null,
    Action<string>? log = null, Func<CancellationToken, Task<string?>>? takeCode = null, string? codexSourceHome = null)
{
    /// <summary>
    /// How long the CLI may run after the typed code before the code counts as rejected. Claude
    /// answers a wrong code with a retry prompt and keeps waiting; a right one exits within seconds.
    /// </summary>
    internal static readonly TimeSpan CodeAcceptanceTimeout = TimeSpan.FromMinutes(2);

    internal const string CodeRejectedDetail = "Claude did not accept the authorization code.";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    [GeneratedRegex(@"https://[^\s<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"\b[A-Z0-9]{4,8}-[A-Z0-9]{4,8}\b")]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"\bsk-ant-[A-Za-z0-9_-]{10,}\b")]
    private static partial Regex ClaudeTokenPattern();

    /// <summary>CSI sequences (cursor moves of a terminal UI included) and OSC sequences such as hyperlinks.</summary>
    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)")]
    private static partial Regex AnsiPattern();

    /// <summary>The Claude setup token this runner restores into its environment at start.</summary>
    public static string ClaudeTokenPath(string stateDir)
        => Path.Combine(stateDir, "provider-auth", "claude-token");

    internal static string CodexCredentialPath() => Path.Combine(
        Environment.GetEnvironmentVariable("CODEX_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"),
        "auth.json");

    public async Task<DeviceLoginCompletionRequest> RunAsync(
        Func<DeviceLoginInstructionsRequest, CancellationToken, Task> publish,
        CancellationToken cancellationToken)
    {
        if (provider is not ("codex" or "claude"))
            return new("failed", "Unsupported device-login provider.");
        var claude = provider == "claude";
        var awaitsCode = claude && takeCode is not null;
        var label = claude ? "Claude" : "Codex";
        var store = credentialFile ?? (claude ? null : CodexCredentialPath());
        if (store is null) return new("failed", "No Claude credential file is configured for this runner.");
        byte[]? previousCredential = null;
        var snapshotReady = false;
        var accepted = false;
        var startedAt = _clock.GetUtcNow();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15), _clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        using var codeWait = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        // The launch spec stays in this launcher; the child only drives the I/O of the process.
        var info = new ProcessStartInfo(binary)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        string[] arguments = claude ? ["setup-token"] : ["login", "--device-auth"];
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        if (!claude && codexSourceHome is not null) info.Environment["CODEX_HOME"] = codexSourceHome;
        info.Environment["NO_BROWSER"] = "1";
        info.Environment["BROWSER"] = "false";
        using IDeviceLoginChild child = awaitsCode
            ? new TerminalDeviceLoginChild(info, _clock, log)
            : new PipedDeviceLoginChild(info, log);
        var started = false;
        var gate = new object();
        string? url = null;
        string? code = null;
        string? token = null;
        var sent = false;
        var closed = false;
        var publishFailed = false;
        var codeWritten = false;
        var codeRejected = false;
        Task publishing = Task.CompletedTask;
        var published = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Capture(string line)
        {
            DeviceLoginInstructionsRequest? instructions = null;
            lock (gate)
            {
                url ??= SafeVerificationUrl(line, provider);
                if (!claude) code ??= DeviceCode(line);
                if (claude) token ??= ClaudeToken(line);
                if (!closed && !sent && url is not null && (claude || code is not null))
                {
                    sent = true;
                    instructions = new(url, code);
                    publishing = Task.Run(() => PublishAsync(instructions));
                }
            }
        }
        async Task PublishAsync(DeviceLoginInstructionsRequest instructions)
        {
            try
            {
                await publish(instructions, deadline.Token);
                published.TrySetResult(true);
            }
            catch (Exception ex)
            {
                // Nobody can see a code that was not published; stop the CLI now instead of
                // leaving it to wait for an authorization until the deadline.
                var stopNow = !deadline.IsCancellationRequested;
                if (stopNow) lock (gate) publishFailed = true;
                published.TrySetException(ex);
                if (stopNow) await deadline.CancelAsync();
                return;
            }
            if (awaitsCode) await DeliverCodeAsync(codeWait.Token);
        }
        // Polls for the Owner's pasted code while the CLI waits and types it into the CLI's
        // terminal once. The CLI answers a rejected code with a retry prompt instead of exiting,
        // so a CLI still running after CodeAcceptanceTimeout counts as a rejected code.
        async Task DeliverCodeAsync(CancellationToken ct)
        {
            var readFailed = false;
            try
            {
                while (true)
                {
                    await Task.Delay(DeviceLoginPoller.PollInterval, _clock, ct);
                    string? pasted;
                    try { pasted = await takeCode!(ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        if (!readFailed) log?.Invoke($"device-login code read failed: {ex.GetType().Name}");
                        readFailed = true;
                        continue;
                    }
                    readFailed = false;
                    if (pasted is null) continue;
                    lock (gate) codeWritten = true;
                    // The server validates the shape; a value that could add a second line is never typed.
                    if (DeviceLoginSessions.IsAuthorizationCode(pasted))
                    {
                        await child.SubmitCodeAsync(pasted.Trim(), ct);
                        await Task.Delay(CodeAcceptanceTimeout, _clock, ct);
                    }
                    lock (gate) codeRejected = true;
                    await deadline.CancelAsync();
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return; // The CLI exited or the sign-in ended.
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                log?.Invoke($"device-login code write failed: {ex.GetType().Name}");
            }
        }
        try
        {
            previousCredential = File.Exists(store)
                ? await File.ReadAllBytesAsync(store, deadline.Token) : null;
            snapshotReady = true;
            if (!await child.StartAsync(Capture, deadline.Token))
                return new("failed", $"The {label} process could not start.");
            started = true;
            var exitCode = await child.WaitForExitAsync(deadline.Token);
            await codeWait.CancelAsync();
            if (sent) await published.Task.WaitAsync(deadline.Token);
            bool wroteCode;
            lock (gate) wroteCode = codeWritten;
            if (wroteCode && exitCode != 0)
                return new("failed", CodeRejectedDetail);
            if (exitCode != 0 || !sent)
                return new("failed", $"{label} device sign-in failed before verification.");
            if (claude) return await AcceptClaudeTokenAsync(store,
                previousCredential is null ? null : SHA256.HashData(previousCredential), token, deadline.Token);
            if (!File.Exists(store))
                return new("failed", "Codex did not create a credential in this runner's CLI home.");
            var newDigest = SHA256.HashData(await File.ReadAllBytesAsync(store, deadline.Token));
            if (previousCredential is not null && SHA256.HashData(previousCredential).SequenceEqual(newDigest))
                return new("failed", "Codex did not update this runner's credential.");
            var verified = probe is not null
                ? await probe(deadline.Token)
                : await ProbeAsync(binary, startedAt, deadline.Token);
            if (!verified) return new("failed", "Codex login completed, but the provider probe did not succeed.");
            deadline.Token.ThrowIfCancellationRequested();
            if (sessionRunning is not null && !await sessionRunning(deadline.Token))
                return new("failed", "The device sign-in session ended before credential acceptance.");
            deadline.Token.ThrowIfCancellationRequested();
            accepted = true;
            return new("completed", "Codex login and a real provider request succeeded.");
        }
        catch (Exception ex)
        {
            if (started) child.Stop();
            lock (gate)
            {
                if (publishFailed)
                    return new("failed", $"The {label} sign-in instructions could not be published.");
                if (codeRejected && !cancellationToken.IsCancellationRequested)
                    return new("failed", CodeRejectedDetail);
            }
            return ex is OperationCanceledException
                ? new("failed", "The device sign-in timed out or was cancelled.")
                : new("failed", $"Device sign-in failed: {ex.GetType().Name}.");
        }
        finally
        {
            // Late output cannot start a publish, and one in flight must not outlive the token
            // source it reads.
            Task pending;
            lock (gate)
            {
                closed = true;
                pending = publishing;
            }
            await deadline.CancelAsync();
            await pending;
            if (!claude && snapshotReady && !accepted)
                await RestoreCredentialAsync(store, previousCredential);
        }
    }

    internal static async Task RestoreCredentialAsync(string path, byte[]? previous)
    {
        if (previous is null)
        {
            if (File.Exists(path)) File.Delete(path);
        }
        else
        {
            var current = File.Exists(path) ? await File.ReadAllBytesAsync(path) : null;
            if (current is null || !previous.SequenceEqual(current))
                await WriteCredentialAsync(path, previous, CancellationToken.None);
        }
    }

    /// <summary>
    /// Claude prints its setup token instead of writing a store. Only the probe children of this
    /// sign-in see the new token; the daemon's environment and token file change only after that
    /// probe succeeds, so the previous credential stays in force after a failed renewal and no
    /// concurrent run ever starts with an unverified token. A cancelled sign-in accepts nothing.
    /// </summary>
    private async Task<DeviceLoginCompletionRequest> AcceptClaudeTokenAsync(string store,
        byte[]? previousDigest, string? token, CancellationToken ct)
    {
        if (token is null) return new("failed", "Claude did not return a setup token to this runner.");
        var content = Encoding.UTF8.GetBytes(token + "\n");
        if (previousDigest is not null && previousDigest.SequenceEqual(SHA256.HashData(content)))
            return new("failed", "Claude did not update this runner's credential.");
        bool verified;
        using (ProviderAuthEnvironment.UseCandidateClaudeToken(token))
            verified = probe is not null
                ? await probe(ct)
                : await (authProbe ?? ProviderAuthProbe.Shared).VerifyCandidateAsync(binary, ct);
        if (!verified) return new("failed", "Claude login completed, but the provider probe did not succeed.");
        ct.ThrowIfCancellationRequested();
        if (sessionRunning is not null && !await sessionRunning(ct))
            return new("failed", "The device sign-in session ended before credential acceptance.");
        ct.ThrowIfCancellationRequested();
        await WriteCredentialAsync(store, content, ct);
        Environment.SetEnvironmentVariable(ProviderAuthEnvironment.ClaudeCodeOAuthToken, token);
        return new("completed", "Claude login and a real provider request succeeded.");
    }

    private static async Task WriteCredentialAsync(string path, byte[] content, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using (var stream = new FileStream(temporary, options))
                await stream.WriteAsync(content, ct);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    internal static string? SafeVerificationUrl(string line, string provider)
    {
        foreach (Match match in UrlPattern().Matches(AnsiPattern().Replace(line, string.Empty)))
        {
            var value = match.Value.TrimEnd('.', ',', ')', '"', '\'');
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0) continue;
            if (DeviceLoginSessions.ProviderOrigin(provider, uri.Host)) return value;
        }
        return null;
    }

    internal static string? DeviceCode(string line)
        => CodePattern().Match(AnsiPattern().Replace(line, string.Empty)).Value is { Length: > 0 } code
            ? code : null;

    internal static string? ClaudeToken(string line)
        => ClaudeTokenPattern().Match(AnsiPattern().Replace(line, string.Empty)).Value is { Length: > 0 } token
            ? token : null;

    private static async Task<bool> ProbeAsync(string binary, DateTimeOffset startedAt, CancellationToken ct)
    {
        var result = await ProviderAuthProbe.Shared.RefreshAsync(binary, ct);
        return result.IsReady && result.Outcome == ProviderProbeOutcome.Healthy
            && result.LastRealSuccessAt >= startedAt;
    }
}

/// <summary>The runner's only device sign-in poller; it serves both providers for this host.</summary>
public sealed class DeviceLoginPoller(TaskServerClient client, Action<string> log,
    string stateDir, string codexBinary = "codex", string claudeBinary = "claude", TimeProvider? clock = null,
    ProviderAuthProbe? authProbe = null)
{
    /// <summary>Claim poll interval while the claim answers, and the running-session state poll interval.</summary>
    internal static readonly TimeSpan PollInterval = ClaimPollPacer.BaseInterval;

    /// <summary>Bounds the completion report on its own, so it still goes out during shutdown.</summary>
    internal static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task RunAsync(CancellationToken ct)
    {
        RestoreClaudeToken();
        var pacer = new ClaimPollPacer("device-login", log);
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                var claim = await client.ClaimDeviceLoginAsync(ct);
                delay = pacer.RecordAnswered();
                if (claim is not null) await ServeAsync(claim, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { delay = pacer.RecordFailed(ex); }
            if (pacer.Stopped) return;
            await Task.Delay(delay, _clock, ct);
        }
    }

    private async Task ServeAsync(DeviceLoginClaimDto claim, CancellationToken ct)
    {
        Directory.CreateDirectory(stateDir);
        FileStream hostLock;
        try
        {
            hostLock = new FileStream(Path.Combine(stateDir, "device-login-" + claim.Provider + ".lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await CompleteAsync(claim.Handle,
                new("failed", "A provider sign-in is already running in this CLI home."));
            return;
        }
        using (hostLock)
        {
            ProviderProcessLease? reservation = null;
            if (claim.Provider == "codex")
            {
                try { reservation = ProviderProcessAdmission.ForHost(log: log).ReserveCodexSignIn(claim.CodexEntryId ?? 1); }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    await CompleteAsync(claim.Handle, new("failed", "The Codex sign-in entry could not be opened."));
                    return;
                }
                if (reservation is null)
                {
                    await CompleteAsync(claim.Handle, new("failed", "The Codex sign-in is currently in use."));
                    return;
                }
            }
            using var signIn = reservation;
            var codexSourceHome = signIn?.SourceHome;
            var claudeFile = DeviceLoginExecutor.ClaudeTokenPath(stateDir);
            var credentialFile = claim.Provider == "claude" ? claudeFile
                : codexSourceHome is not null ? Path.Combine(codexSourceHome, "auth.json") : null;
            var previousCredential = credentialFile is not null && File.Exists(credentialFile)
                ? await File.ReadAllBytesAsync(credentialFile, ct) : null;
            var previousClaudeToken = claim.Provider == "claude"
                ? Environment.GetEnvironmentVariable(ProviderAuthEnvironment.ClaudeCodeOAuthToken) : null;
            var remaining = claim.ExpiresAt - _clock.GetUtcNow().UtcDateTime;
            using var expiry = new CancellationTokenSource(
                remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, _clock);
            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
            var watch = WatchAsync(claim.Handle, session);
            var executor = claim.Provider switch
            {
                "codex" => new DeviceLoginExecutor(codexBinary, credentialFile, clock: _clock,
                    probe: token => CodexPoolProbe.VerifyAsync(codexBinary, codexSourceHome!, token),
                    codexSourceHome: codexSourceHome,
                    sessionRunning: async token => await client.DeviceLoginStateAsync(claim.Handle, token) == "running",
                    log: log),
                "claude" => new DeviceLoginExecutor(claudeBinary,
                    claudeFile, clock: _clock, provider: "claude",
                    authProbe: authProbe,
                    sessionRunning: async token => await client.DeviceLoginStateAsync(claim.Handle, token) == "running",
                    log: log, takeCode: token => client.TakeDeviceLoginCodeAsync(claim.Handle, token)),
                _ => null,
            };
            DeviceLoginCompletionRequest result;
            try
            {
                result = executor is not null
                    ? await executor.RunAsync(
                        (instructions, token) => client.ReportDeviceLoginInstructionsAsync(
                            claim.Handle, instructions, token), session.Token)
                    : new DeviceLoginCompletionRequest("failed", "Unsupported device-login provider.");
            }
            catch (Exception ex)
            {
                log($"device-login executor failed: {ex.GetType().Name}");
                result = new("failed", "The device sign-in could not finish.");
            }
            finally
            {
                await session.CancelAsync();
                await watch;
            }
            var accepted = false;
            try { accepted = await CompleteAsync(claim.Handle, result); }
            finally
            {
                if (credentialFile is not null && result.Result == "completed" && !accepted)
                {
                    await DeviceLoginExecutor.RestoreCredentialAsync(credentialFile, previousCredential);
                    if (claim.Provider == "claude")
                        Environment.SetEnvironmentVariable(ProviderAuthEnvironment.ClaudeCodeOAuthToken, previousClaudeToken);
                    log($"device-login {claim.Provider} credential restored after completion rejection");
                }
            }
            if (result.Result == "completed" && accepted)
            {
                if (codexSourceHome is not null)
                {
                    File.Delete(Path.Combine(codexSourceHome, ".studio-sign-in-invalid"));
                    // The follow-up status check takes one place of its own.
                    signIn?.Dispose();
                }
                RunnerModelAcceptanceProbe.Shared.Invalidate(claim.Provider);
                if (claim.Provider == "codex" && (claim.CodexEntryId is null or 1))
                    await ProviderAuthProbe.Shared.RefreshAsync(codexBinary, ct);
            }
            log($"device-login provider={claim.Provider} result={result.Result}");
        }
    }

    /// <summary>
    /// Reads the session state back while the CLI runs. A Studio cancel, a Task Server timeout or
    /// a forgotten session cancels the sign-in, which stops the CLI before it can authorize the host.
    /// </summary>
    private async Task WatchAsync(string handle, CancellationTokenSource session)
    {
        var readFailed = false;
        try
        {
            while (true)
            {
                await Task.Delay(PollInterval, _clock, session.Token);
                string? state;
                try { state = await client.DeviceLoginStateAsync(handle, session.Token); }
                catch (Exception ex) when (ex is not OperationCanceledException || !session.IsCancellationRequested)
                {
                    if (!readFailed) log($"device-login state read failed: {ex.GetType().Name}");
                    readFailed = true;
                    continue;
                }
                readFailed = false;
                if (state == "running") continue;
                log($"device-login session is {state ?? "gone"} on the Task Server; stopping the CLI");
                await session.CancelAsync();
                return;
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
            return; // The sign-in ended; nothing left to watch.
        }
    }

    private async Task<bool> CompleteAsync(string handle, DeviceLoginCompletionRequest result)
    {
        using var timeout = new CancellationTokenSource(CompletionTimeout, _clock);
        try
        {
            await client.CompleteDeviceLoginAsync(handle, result, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || timeout.IsCancellationRequested)
        {
            log($"device-login completion response uncertain: {ex.GetType().Name}");
            using var reconciliation = new CancellationTokenSource(CompletionTimeout, _clock);
            try
            {
                var state = await client.DeviceLoginStateAsync(handle, reconciliation.Token);
                if (state == result.Result) return true;
                if (state is "failed" or "completed") return false;
                if (ex is TaskServerException { StatusCode: 409 }) return false;
            }
            catch (Exception readError)
            {
                log($"device-login completion state read failed: {readError.GetType().Name}");
            }
            // A lost response may follow a committed transition. Keep the verified credential
            // while the server outcome is unknown instead of restoring a stale one.
            log("device-login completion remains uncertain; retaining verified credential");
            return true;
        }
    }

    /// <summary>
    /// Runs before the first await, so the daemon's CLIs start with the accepted token. Precedence
    /// (AGT-3225): the <c>provider-auth/claude-token</c> file wins over a
    /// <c>CLAUDE_CODE_OAUTH_TOKEN</c> from runner.env. The file is written only after a verified
    /// Studio sign-in, so it is the newer operator decision; otherwise every restart would undo
    /// that sign-in. Deleting the file returns the runner to its runner.env token. Logs the active
    /// source, never the value.
    /// </summary>
    internal void RestoreClaudeToken()
    {
        var path = DeviceLoginExecutor.ClaudeTokenPath(stateDir);
        var fromEnvironment = !string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable(ProviderAuthEnvironment.ClaudeCodeOAuthToken));
        try
        {
            var stored = File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
            if (stored.Length > 0)
            {
                Environment.SetEnvironmentVariable(ProviderAuthEnvironment.ClaudeCodeOAuthToken, stored);
                log("device-login claude token source=provider-auth-file"
                    + (fromEnvironment ? " (overrides runner.env)" : string.Empty));
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"device-login claude token restore failed: {ex.GetType().Name}");
        }
        log($"device-login claude token source={(fromEnvironment ? "runner-env" : "none")}");
    }
}
