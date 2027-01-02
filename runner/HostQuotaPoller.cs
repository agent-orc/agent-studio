using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using Porta.Pty;

namespace AgentRunner;

/// <summary>Claims the Task Server's single subscription probe lease, then reads locally.</summary>
internal sealed class HostQuotaPoller(TaskServerClient client, RunnerOptions options, Action<string> log,
    TimeProvider? timeProvider = null, RunnerModelAcceptanceProbe? modelProbe = null)
{
    internal const string NoUsageAnswer = "The usage request got no answer.";
    internal static readonly TimeSpan UsageRequestLimit = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan BusyRetry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
    private readonly RunnerModelAcceptanceProbe _modelProbe = modelProbe ?? RunnerModelAcceptanceProbe.Shared;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public Task PollAsync(CancellationToken ct)
        => Task.WhenAll(PollProviderAsync("claude", ct), PollProviderAsync("codex", ct));

    private async Task PollProviderAsync(string provider, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var attemptedAt = _clock.GetUtcNow().UtcDateTime;
            DateTime? nextAt = null;
            try
            {
                var account = HostQuotaIdentity.Observe(provider);
                var requestKey = !account.IsAlias && account.Digest is { } digest
                    ? digest : ProviderAccountDigest.Create(provider, null);
                var claim = await client.ClaimHostQuotaAsync(
                    new(client.RunnerInstanceId, provider, requestKey, account), ct);
                if (claim is null) return; // Older Task Server or local compatibility profile.
                var key = claim.SubscriptionKey ?? requestKey;
                var binary = provider == "claude" ? options.ClaudeCliBin : options.CodexCliBin;
                if (claim.Reading is { Error: null } cached && cached.SubscriptionKey == key && cached.Provider == provider)
                    Observe(cached.ObservedAt, cached.Windows);
                if (!claim.Granted) nextAt = claim.NextAt;
                else if (claim.ProbeId is { } probeId)
                {
                    var reading = (provider == "claude" ? await RequestClaudeUsageAsync(ct) : null)
                        ?? await HostQuotaReader.ReadAsync(provider, binary, ct, log);
                    var current = HostQuotaIdentity.Observe(provider);
                    if (account.Digest == current.Digest && account.IsAlias == current.IsAlias
                        && (account.Digest is not null || account.Generation == current.Generation))
                    {
                        await client.ReportHostQuotaAsync(new(
                            client.RunnerInstanceId, provider, requestKey, probeId,
                            reading.ObservedAt, reading.CliVersion, reading.Plan,
                            reading.Windows, reading.Error, reading.HostTimeZone), ct);
                        if (reading.Error is null) Observe(reading.ObservedAt, reading.Windows);
                    }
                }

                void Observe(DateTime at, IReadOnlyList<HostQuotaWindowDto> windows)
                {
                    if (_modelProbe.ObserveUsage(provider, key, at, windows))
                        ProviderAuthProbe.Shared.UsageWindowChanged(binary, at);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                // CLI output and credential data must never enter runtime logs.
                log($"host quota {provider} transport failed: {exception.GetType().Name}");
            }
            var delay = PollInterval;
            if (nextAt is { } retryAt && retryAt > attemptedAt)
            {
                var untilRetry = retryAt - _clock.GetUtcNow().UtcDateTime;
                delay = TimeSpan.FromTicks(Math.Clamp(untilRetry.Ticks, 0, PollInterval.Ticks));
            }
            try { await Task.Delay(delay, _clock, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
    }

    /// <summary>
    /// Reads the usage from the answer to one short request. Null means that only
    /// the <c>/usage</c> window can tell: no Claude model is configured, or the
    /// request succeeded without usage numbers.
    /// </summary>
    private async Task<HostQuotaRead?> RequestClaudeUsageAsync(CancellationToken ct)
    {
        if (UsageModel(_modelProbe.ConfiguredModels) is not { } model) return null;
        var result = await SendUsageRequestAsync(model, ct);
        var observed = _clock.GetUtcNow().UtcDateTime;
        // A request refused at the limit fails but still carries the usage line.
        var windows = ClaudeUsageMessage.Read(result.StdOut).Select(window => new HostQuotaWindowDto(
            window.Label, window.UsedPct, window.ResetAt, window.ResetLabel)).ToArray();
        if (windows.Length == 0 && result.Success) return null;
        var version = ClaudeUsageMessage.ReadCliVersion(result.StdOut);
        var error = windows.Length == 0 ? NoUsageAnswer : null;
        log($"host quota claude (CLI {version ?? "unknown"}): {error ?? HostQuotaText.Windows(windows)}");
        return new(observed, version, null, windows, error, TimeZoneInfo.Local.Id);
    }

    private async Task<ProcessResult> SendUsageRequestAsync(string model, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(UsageRequestLimit, _clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            while (true)
            {
                var result = await _modelProbe.SendRequestAsync(CliSelection.ClaudeCli, model, deadline.Token);
                if (result.Success || result.StdErr != ProviderRealRequestHostFlight.InProgress) return result;
                await Task.Delay(BusyRetry, _clock, deadline.Token);
            }
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            // A timeout or a launch failure is a failed reading, so the server can ask another host.
            return new ProcessResult(1, "", $"usage request failed: {exception.GetType().Name}");
        }
    }

    /// <summary>The cheapest configured Claude model: haiku, then sonnet, then the first one.</summary>
    private static string? UsageModel(IReadOnlyList<(string Provider, string Model)> configured)
    {
        var models = configured.Where(route => route.Provider == CliSelection.ClaudeCli)
            .Select(route => route.Model).ToArray();
        return models.FirstOrDefault(model => model.Contains("haiku", StringComparison.OrdinalIgnoreCase))
            ?? models.FirstOrDefault(model => model.Contains("sonnet", StringComparison.OrdinalIgnoreCase))
            ?? models.FirstOrDefault();
    }
}

public static class HostQuotaIdentity
{
    public static string DigestAccount(string provider, string? identity)
        => ProviderAccountDigest.Create(provider, identity);

    public static ProviderAccountObservation Observe(string provider, string? homeDirectory = null,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? Variable(string name) => environment is null
            ? Environment.GetEnvironmentVariable(name) : environment.GetValueOrDefault(name);
        var before = ProviderCredentialMonitor.Inspect(provider, home, environment);
        if (before is not { EffectiveSource: "native-cli-store", CredentialGeneration: { } generation })
            return new(null, null);

        var (identity, alias, native) = provider switch
        {
            "codex" => CodexIdentity(Path.Combine(Variable("CODEX_HOME") ?? Path.Combine(home, ".codex"), "auth.json")),
            "claude" => ClaudeIdentity(home, Variable("CLAUDE_CONFIG_DIR")),
            _ => (null, false, false)
        };

        // A credential store rewrite during observation must not pair an old
        // account with a new generation.
        var after = ProviderCredentialMonitor.Inspect(provider, home, environment);
        if (!native || after.EffectiveSource != before.EffectiveSource || after.CredentialGeneration != generation)
            return new(null, null);
        return new(identity is null ? null : DigestAccount(provider, identity), generation, alias);
    }

    private static (string? Identity, bool Alias, bool Native) CodexIdentity(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (Field(root, "auth_mode") is { } mode && mode != "chatgpt") return (null, false, false);
            if (root.TryGetProperty("tokens", out var tokens))
            {
                var account = Field(tokens, "account_id") ?? Field(root, "account_id");
                if (account is not null) return (account, false, true);
                if (Field(tokens, "id_token")?.Split('.') is { Length: >= 2 } parts)
                {
                    var payload = parts[1].Replace('-', '+').Replace('_', '/');
                    payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
                    using var claims = JsonDocument.Parse(Convert.FromBase64String(payload));
                    if (Field(claims.RootElement, "sub") is { } subject) return (subject, true, true);
                }
            }
            if (Field(root, "account_id") is { } id) return (id, false, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or JsonException or InvalidOperationException or FormatException) { }
        return (null, false, true);
    }

    private static (string? Identity, bool Alias, bool Native) ClaudeIdentity(string home, string? config)
    {
        var paths = config is null ? new[] { Path.Combine(home, ".claude.json") }
            : new[] { Path.Combine(config, ".claude.json"), Path.Combine(config, "settings.json") };
        foreach (var path in paths.Where(File.Exists))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (!document.RootElement.TryGetProperty("oauthAccount", out var account)) continue;
                if (Field(account, "accountUuid") is { } uuid) return (uuid, false, true);
                if (Field(account, "emailAddress") is { } email) return (email, true, true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or JsonException or InvalidOperationException) { }
        }
        return (null, false, true);
    }

    private static string? Field(JsonElement owner, string name)
        => owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : null;
}

public sealed record HostQuotaRead(DateTime ObservedAt, string? CliVersion, string? Plan,
    IReadOnlyList<HostQuotaWindowDto> Windows, string? Error, string? HostTimeZone = null);

public static class HostQuotaReader
{
    private static readonly Regex Ansi = new(@"\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)",
        RegexOptions.Compiled);
    private const int Columns = 160;
    private const int Rows = 40;
    private static readonly Regex CodexReady = new(@"OpenAI\s*Codex|model:", RegexOptions.IgnoreCase);
    private static readonly Regex CodexStatus = new(@"5h\s*limit|Weekly\s*limit|Account:", RegexOptions.IgnoreCase);

    public static async Task<HostQuotaRead> ReadAsync(string provider, string binary,
        CancellationToken cancellationToken, Action<string>? log = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(65));
        var ct = deadline.Token;
        string? version = null;
        string? plan = null;
        QuotaTerminal? terminal = null;
        HostQuotaRead Failure(string reason)
        {
            var detail = provider == "claude" && terminal is not null
                ? ClaudeInteractiveStartup.DescribeFailure(reason, terminal.Screen()) : reason;
            log?.Invoke($"host quota {provider} (CLI {version ?? "unknown"}): {detail}");
            return new(DateTime.UtcNow, version, plan, [], reason, TimeZoneInfo.Local.Id);
        }

        try
        {
            var scratch = Path.Combine(Path.GetTempPath(), "agent-host-quota", provider);
            Directory.CreateDirectory(scratch);
            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
                if (entry.Key is string key && entry.Value is string value) environment[key] = value;
            environment["TERM"] = "xterm-256color";
            environment["NO_COLOR"] = "1";
            environment["CLAUDE_CODE_DISABLE_AUTOUPDATER"] = "1";
            environment["DISABLE_AUTOUPDATER"] = "1";
            var connection = await PtyProvider.SpawnAsync(new PtyOptions
            {
                Name = "xterm-256color", Cols = Columns, Rows = Rows, Cwd = scratch,
                App = binary, CommandLine = [], Environment = environment
            }, ct);
            await using var session = new QuotaTerminal(connection);
            terminal = session;
            void RememberVersion() => version = ReadVersion(provider, session.Snapshot()) ?? version;
            void ClearStartupBuffer()
            {
                RememberVersion();
                plan = ClaudePlan(session.Snapshot()) ?? plan;
                session.Clear();
            }
            await session.IdleAsync(1500, 8000, ct);
            RememberVersion();
            if (provider == "claude")
            {
                if (await ClaudeFolderTrust.AcceptAsync(session.SnapshotRaw, ClearStartupBuffer, session.SendAsync,
                    () => session.ExitCode, ct))
                    await session.IdleAsync(800, 5000, ct);
                await session.SendIfAsync(ClaudeInteractiveStartup.Theme.ToString(), "\r", 3500, ct, ClearStartupBuffer);
                await session.SendIfAsync(ClaudeInteractiveStartup.Upsell.ToString(), "\x1b", 3500, ct, ClearStartupBuffer,
                    ClaudeInteractiveStartup.CanSendCommand);
                await session.SendIfAsync(ClaudeInteractiveStartup.Upsell.ToString(), "\x1b", 2500, ct, ClearStartupBuffer,
                    ClaudeInteractiveStartup.CanSendCommand);
                await session.WaitAsync(ClaudeInteractiveStartup.Ready, 10000, ct);
                RememberVersion();
                ClaudeFolderTrust.ThrowIfExited(session.ExitCode);
                if (!ClaudeInteractiveStartup.CanSendCommand(session.Snapshot(), session.Screen()))
                    return Failure("Claude startup dialog remained open.");
                await session.SendAsync("/usage\r", ct);
                await ClaudeInteractiveStartup.WaitForUsageAsync(
                    session.Screen, session.SendAsync, () => session.Ended, ct);
            }
            else
            {
                await session.SendIfAsync(@"trust\s*the\s*contents|Yes,\s*continue", "\r", 4000, ct);
                await session.SendIfAsync(@"Update\s*available|Skip\s*until\s*next\s*version", "\x1b[B\r", 4000, ct);
                await session.SendIfAsync(@"hooks?\s*need\s*review|Press\s*t\s*to\s*trust\s*all", "\x1b", 3000, ct);
                await session.WaitAsync(CodexReady, 10000, ct);
                await session.SendAsync("/status", ct);
                await Task.Delay(500, ct);
                await session.SendAsync("\r", ct);
                await session.WaitAsync(CodexStatus, 10000, ct);
            }
            await session.IdleAsync(1200, 6000, ct);
            var output = provider == "claude" ? session.Screen() : session.Snapshot();
            RememberVersion();
            if (provider == "claude")
            {
                var panel = ClaudeInteractiveStartup.PanelState(output);
                if (panel == ClaudeUsagePanelState.Absent && !ClaudeInteractiveStartup.UsagePanel.IsMatch(output))
                    ClaudeFolderTrust.ThrowIfExited(session.ExitCode);
                // A loading or failed panel also shows session statistics, which are not a quota reading.
                if (ClaudeInteractiveStartup.PanelFailure(panel) is { } reason) return Failure(reason);
            }
            var observed = DateTime.UtcNow;
            var parsed = provider == "claude"
                ? SubscriptionQuotaParser.ParseClaude(output, observed)
                : SubscriptionQuotaParser.ParseCodex(output, observed, TimeZoneInfo.Local);
            plan = provider == "claude" ? ClaudePlan(session.Snapshot()) ?? plan : SubscriptionQuotaParser.CodexPlan(output);
            var windows = parsed.Select(window => new HostQuotaWindowDto(
                window.Label, window.UsedPct, window.ResetAt, window.ResetLabel)).ToArray();
            var error = windows.Length == 0
                ? output.Contains("login", StringComparison.OrdinalIgnoreCase)
                    ? "Provider sign-in is unavailable."
                    : "Quota panel did not contain a parseable window."
                : null;
            if (error is not null) return Failure(error);
            log?.Invoke($"host quota {provider} (CLI {version ?? "unknown"}): {HostQuotaText.Windows(windows)}");
            return new(observed, version, plan, windows, null, TimeZoneInfo.Local.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (ClaudeStartupException exception)
        {
            return Failure(exception.Message);
        }
        catch (OperationCanceledException)
        {
            return Failure((terminal is null ? null : ClaudeInteractiveStartup.PanelFailure(
                ClaudeInteractiveStartup.PanelState(terminal.Screen()))) ?? "Quota probe timed out.");
        }
        catch (Exception exception)
        {
            return Failure(exception is System.ComponentModel.Win32Exception or FileNotFoundException
                    ? "Provider CLI is unavailable on this host."
                    : "Host quota probe failed.");
        }
    }

    private static string? ReadVersion(string provider, string output)
    {
        var match = provider == "claude"
            ? Regex.Match(output, @"Claude\s*Code\s*v?\s*(?<version>\d+\.\d+\.\d+)", RegexOptions.IgnoreCase)
            : Regex.Match(output, @"(?:OpenAI\s*)?Codex\s*(?:\(\s*)?v?\s*(?<version>\d+\.\d+\.\d+)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["version"].Value : null;
    }

    private static string? ClaudePlan(string output)
        => Regex.Match(output, @"Claude\s*(Pro\+?|Free|Team|Max(?:\s*\d+x)?|Enterprise)", RegexOptions.IgnoreCase)
            is { Success: true } plan ? plan.Groups[1].Value : null;

    private sealed class QuotaTerminal : IAsyncDisposable
    {
        private readonly IPtyConnection _connection;
        private readonly StringBuilder _buffer = new();
        private readonly TerminalScreen _screen = new(Columns, Rows);
        private readonly object _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _reader;
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int? ExitCode => _exited.Task.IsCompletedSuccessfully ? _exited.Task.Result : null;
        public bool Ended => _reader.IsCompleted && ExitCode is not null;
        private DateTime _lastByte = DateTime.UtcNow;

        public QuotaTerminal(IPtyConnection connection)
        {
            _connection = connection;
            connection.ProcessExited += (_, e) => _exited.TrySetResult(e.ExitCode);
            if (connection.WaitForExit(0)) _exited.TrySetResult(connection.ExitCode);
            _reader = Task.Run(ReadAsync);
        }

        private async Task ReadAsync()
        {
            var bytes = new byte[4096];
            var decoder = Encoding.UTF8.GetDecoder();
            var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var count = await _connection.ReaderStream.ReadAsync(bytes, _stop.Token);
                    if (count <= 0) break;
                    lock (_gate)
                    {
                        var decoded = decoder.GetChars(bytes, 0, count, chars, 0);
                        _buffer.Append(chars, 0, decoded);
                        _screen.Write(chars.AsSpan(0, decoded));
                        if (_buffer.Length > 64 * 1024) _buffer.Remove(0, _buffer.Length - 64 * 1024);
                        _lastByte = DateTime.UtcNow;
                    }
                }
            }
            catch (Exception) { }
        }

        public string SnapshotRaw()
        {
            lock (_gate) return _buffer.ToString();
        }

        public string Snapshot() => Ansi.Replace(SnapshotRaw(), "");

        /// <summary>What the terminal shows now. <see cref="Clear"/> does not change it.</summary>
        public string Screen()
        {
            lock (_gate) return _screen.Render();
        }

        public void Clear()
        {
            lock (_gate) _buffer.Clear();
        }

        public async Task<bool> WaitAsync(Regex pattern, int timeoutMs, CancellationToken ct)
        {
            var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < until)
            {
                ct.ThrowIfCancellationRequested();
                var ended = Ended;
                if (pattern.IsMatch(Snapshot())) return true;
                if (ended) return false;
                await Task.Delay(100, ct);
            }
            return false;
        }

        public async Task SendIfAsync(string pattern, string keys, int timeoutMs, CancellationToken ct,
            Action? beforeSend = null, Func<string, bool>? skipWhen = null)
        {
            if (await WaitAsync(new Regex(pattern, RegexOptions.IgnoreCase), timeoutMs, ct) && ExitCode is null
                && skipWhen?.Invoke(Snapshot()) != true)
            {
                beforeSend?.Invoke();
                await SendAsync(keys, ct);
                await IdleAsync(800, 5000, ct);
            }
        }

        public async Task SendAsync(string keys, CancellationToken ct)
        {
            try
            {
                await _connection.WriterStream.WriteAsync(Encoding.UTF8.GetBytes(keys), ct);
                await _connection.WriterStream.FlushAsync(ct);
            }
            catch (IOException) when (ExitCode is not null)
            {
                throw new ClaudeStartupException($"Provider CLI exited before the requested panel appeared (exit code {ExitCode}).");
            }
        }

        public async Task IdleAsync(int idleMs, int timeoutMs, CancellationToken ct)
        {
            var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < until)
            {
                ct.ThrowIfCancellationRequested();
                if (Ended) return;
                lock (_gate) if ((DateTime.UtcNow - _lastByte).TotalMilliseconds >= idleMs) return;
                await Task.Delay(75, ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { _connection.Kill(); } catch (Exception) { }
            try { await _reader.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
            _connection.Dispose();
            _stop.Dispose();
        }
    }
}
