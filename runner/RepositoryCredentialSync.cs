using System.Text.Json;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentRunner;

internal static class RepositoryCredentialPaths
{
    /// <summary>
    /// One folder per role. A coding and a review role on one state folder once
    /// wrote the same store, and the review role's read tokens replaced the coding
    /// role's write tokens a second later (1 November 2026).
    /// </summary>
    // Absolute, because Git refuses a relative include in process-level configuration.
    public static string Folder(string stateDir, string role) => Path.GetFullPath(Path.Combine(Root(stateDir), RoleSegment(role)));
    public static string GitStore(string stateDir, string role) => Path.Combine(Folder(stateDir, role), "git-credentials");
    public static string GitConfig(string stateDir, string role) => GitStore(stateDir, role) + ".config";
    /// <summary>Only a review role writes it; its detached workers read it from the state folder in their spec.</summary>
    public static string ReviewStore(string stateDir) => Path.Combine(Folder(stateDir, "review"), "review-credentials");
    public static string EarliestExpiry(string stateDir, string role) => Path.Combine(Folder(stateDir, role), "earliest-expiry");
    public static string OwnerLock(string stateDir, string role) => Path.Combine(Folder(stateDir, role), "owner.lock");
    public static string Owner(string stateDir, string role) => Path.Combine(Folder(stateDir, role), "owner");

    public static bool IsCurrent(string stateDir, string role, DateTime utcNow)
    {
        try
        {
            return DateTime.TryParse(File.ReadAllText(EarliestExpiry(stateDir, role)), null,
                System.Globalization.DateTimeStyles.RoundtripKind, out var expiry)
                && expiry.ToUniversalTime() > utcNow;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string Root(string stateDir) => Path.GetFullPath(Path.Combine(stateDir, "github-app"));

    private static string RoleSegment(string role)
    {
        var segment = role.Trim().ToLowerInvariant();
        if (segment.Length == 0 || !segment.All(character => character is (>= 'a' and <= 'z') or '-'))
            throw new ArgumentException($"Role '{role}' cannot name a credential folder.", nameof(role));
        return segment;
    }
}

/// <summary>
/// The credential folder of one role on one state folder belongs to one process.
/// A second process that would write the same files refuses to start instead of
/// silently replacing the first one's tokens. The lock is the operating system's,
/// so a crashed owner never blocks its replacement.
/// </summary>
public sealed class RepositoryCredentialOwnership : IDisposable
{
    private readonly FileStream _lock;

    private RepositoryCredentialOwnership(FileStream fileLock) => _lock = fileLock;

    public static RepositoryCredentialOwnership Claim(string stateDir, string role, string runnerId)
    {
        var folder = RepositoryCredentialPaths.Folder(stateDir, role);
        Directory.CreateDirectory(folder);
        var lockPath = RepositoryCredentialPaths.OwnerLock(stateDir, role);
        var ownerPath = RepositoryCredentialPaths.Owner(stateDir, role);
        FileStream fileLock;
        try
        {
            fileLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception)
        {
            string holder;
            try { holder = File.Exists(ownerPath) ? File.ReadAllText(ownerPath).Trim() : "unknown"; }
            catch (Exception readFailure) when (readFailure is IOException or UnauthorizedAccessException) { holder = "unknown"; }
            throw new RepositoryCredentialCollisionException(
                $"Another agent-host process already keeps the {role} repository credentials in '{folder}' ({holder}). " +
                $"Two processes with role {role} share the state folder '{Path.GetFullPath(stateDir)}'. " +
                "Give each one its own RUNNER_STATE_DIR, or stop the other process.", exception);
        }
        try
        {
            File.WriteAllText(ownerPath, $"runner={runnerId} role={role} pid={Environment.ProcessId}\n");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The lock is the claim; the owner line only names the holder in a refusal.
        }
        return new RepositoryCredentialOwnership(fileLock);
    }

    public void Dispose() => _lock.Dispose();
}

public sealed class RepositoryCredentialCollisionException(string message, Exception inner)
    : InvalidOperationException(message, inner);

/// <summary>
/// Keeps this host's GitHub App tokens fresh. Tokens live for an hour, so the
/// files hold nothing worth stealing for long; the server decides which
/// repositories and which access level this host's credential may have.
/// </summary>
public sealed class RepositoryCredentialSync(
    RunnerOptions options,
    TaskServerClient client,
    Action<string> log,
    TimeProvider? clock = null)
{
    private static readonly TimeSpan FailureRetry = TimeSpan.FromSeconds(60);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _round = new(1, 1);
    private string? _lastState;
    private string? _writtenFingerprint;
    private volatile string? _accessRefusal;
    private bool Enrolled => options.EnrolledRepositoryIdentity || client.UsesEnrolledRepositoryIdentity;

    /// <summary>
    /// Changes whenever the files this role's Git reads change. Random, so nothing
    /// about a token leaves the host; the server re-runs a failed delivery
    /// preflight at once when it sees a new value.
    /// </summary>
    public string Generation { get; private set; } = Guid.NewGuid().ToString("N");

    public string? AccessRefusal => _accessRefusal;

    /// <summary>Coding and integration publish. Review requests read access.</summary>
    private string Access => options.Role is "coding" or "integration" ? RepositoryAccess.Write : RepositoryAccess.Read;

    public async Task PollAsync(CancellationToken shutdown)
    {
        while (!shutdown.IsCancellationRequested)
        {
            TimeSpan wait;
            try { wait = await SyncOnceAsync(shutdown); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                // One bad round must never end the renewal: tokens would then run out silently.
                Report("failed:" + exception.GetType().Name, $"failed type={exception.GetType().Name}");
                wait = FailureRetry;
            }
            try { await Task.Delay(wait, _clock, shutdown); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return; }
        }
    }

    /// <summary>
    /// An extra round outside the schedule, for a push the remote refused. True when
    /// this role holds App tokens afterwards.
    /// </summary>
    public async Task<bool> RefreshAsync(CancellationToken ct)
    {
        await SyncOnceAsync(ct);
        return AccessRefusal is null && File.Exists(RepositoryCredentialPaths.GitStore(options.StateDir, options.Role));
    }

    /// <summary>One round, never throwing for a server or file problem. Returns the wait before the next round.</summary>
    public async Task<TimeSpan> SyncOnceAsync(CancellationToken ct)
    {
        await _round.WaitAsync(ct);
        try { return await SyncRoundAsync(ct); }
        finally { _round.Release(); }
    }

    private async Task<TimeSpan> SyncRoundAsync(CancellationToken ct)
    {
        try
        {
            RepositoryCredentialsResponse? response;
            try
            {
                response = await client.GetRepositoryCredentialsAsync(options.RunnerId, Access, ReadHostKey(), ct);
            }
            catch (TaskServerException exception) when (exception.StatusCode is 401 or 403)
            {
                ReportRefusal(exception);
                // Revoked access clears the role's token files before their expiry.
                Clear();
                return TimeSpan.FromSeconds(GitHubAppBroker.HostRefreshSeconds);
            }
            if (response is null)
            {
                Clear();
                _accessRefusal = null;
                Report("no-app", "no GitHub App reaches a repository of this host");
                return TimeSpan.FromSeconds(GitHubAppBroker.HostRefreshSeconds);
            }
            var credentials = response.Credentials.Where(item => item.Access == Access
                && item.ExpiresAtUtc > _clock.GetUtcNow().UtcDateTime).ToArray();
            if (credentials.Length == 0) Clear();
            else Write(credentials);
            _accessRefusal = null;
            Report("ready:" + credentials.Length, $"repositories={credentials.Length} access={Access}");
            return TimeSpan.FromSeconds(Math.Clamp(response.RefreshAfterSeconds, 60, 900));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException
                                              or UnauthorizedAccessException or ArgumentException
                                              or JsonException or NotSupportedException)
        {
            PruneExpired();
            Report("deferred:" + exception.GetType().Name, $"deferred type={exception.GetType().Name}");
            return FailureRetry;
        }
    }

    private void ReportRefusal(TaskServerException exception)
    {
        var required = Access == RepositoryAccess.Write ? "read and push" : "read";
        var refusal = exception.ErrorCode switch
        {
            RepositoryCredentialErrors.NoAccess => "This runner's credential has no repository access.",
            RepositoryCredentialErrors.WriteDenied => "This runner's credential has read-only repository access.",
            _ => null,
        };
        // A temporary authentication failure does not erase a known repository refusal.
        string detail;
        if (!Enrolled && exception.ErrorCode is (RepositoryCredentialErrors.HostKeyRequired or RepositoryCredentialErrors.HostKeyWriteDenied))
        {
            var readOnly = exception.ErrorCode == RepositoryCredentialErrors.HostKeyWriteDenied;
            var problem = readOnly
                ? "This host key may only read repositories."
                : "This host requires a valid repository host key.";
            detail = $"{problem} Check {RunnerOptions.RepositoryKeyFileVariable} for a host key with permission to {required}.";
            // The host opts in through its key file. The server's App connection can serve other hosts.
            _accessRefusal = readOnly || !string.IsNullOrWhiteSpace(options.RepositoryKeyFile) ? detail : null;
        }
        else if (refusal is not null)
        {
            var grant = client.UsesStandaloneTaskServer
                ? "Re-enroll this host with a Task Server coding enrollment that grants repository write access, then install the new credential."
                : $"In Studio, open Access > Runners, issue a new credential with repository access to {required}, and install it on this host.";
            detail = $"{refusal} {grant}";
            _accessRefusal = detail;
        }
        else
        {
            detail = "Check this host's runner credential.";
        }
        Report($"refused:{exception.StatusCode}:{exception.ErrorCode}", $"refused status={exception.StatusCode}. {detail}");
    }

    private void Write(IReadOnlyList<RepositoryCredential> credentials)
    {
        var state = options.StateDir;
        var role = options.Role;
        var store = RepositoryCredentialPaths.GitStore(state, role);
        var content = RepositoryGitCredentialFiles.RenderGitStore(credentials);
        // Publish the validity marker last. A partial write leaves no usable generation.
        var expiryPath = RepositoryCredentialPaths.EarliestExpiry(state, role);
        if (File.Exists(expiryPath)) File.Delete(expiryPath);
        RepositoryGitCredentialFiles.WriteProtected(store, content);
        RepositoryGitCredentialFiles.WriteProtected(RepositoryCredentialPaths.GitConfig(state, role),
            RepositoryGitCredentialFiles.RenderGitConfig(store, credentials));
        if (role == "review")
            RepositoryGitCredentialFiles.WriteProtected(RepositoryCredentialPaths.ReviewStore(state),
                RepositoryGitCredentialFiles.RenderReviewStore(credentials));
        RepositoryGitCredentialFiles.WriteProtected(expiryPath,
            credentials.Min(item => item.ExpiresAtUtc).ToString("O"));
        Changed(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))));
    }

    private void Clear()
    {
        var state = options.StateDir;
        var role = options.Role;
        var paths = new List<string>
        {
            RepositoryCredentialPaths.EarliestExpiry(state, role),
            RepositoryCredentialPaths.GitConfig(state, role),
            RepositoryCredentialPaths.GitStore(state, role),
        };
        if (role == "review") paths.Add(RepositoryCredentialPaths.ReviewStore(state));
        foreach (var path in paths)
            if (File.Exists(path)) File.Delete(path);
        Changed("cleared");
    }

    private void Changed(string fingerprint)
    {
        if (fingerprint == _writtenFingerprint) return;
        _writtenFingerprint = fingerprint;
        Generation = Guid.NewGuid().ToString("N");
    }

    /// <summary>While the server is away, an expired token must not shadow the host's older credential.</summary>
    private void PruneExpired()
    {
        var path = RepositoryCredentialPaths.EarliestExpiry(options.StateDir, options.Role);
        if (!File.Exists(path)) return;
        if (DateTime.TryParse(File.ReadAllText(path), null, System.Globalization.DateTimeStyles.RoundtripKind, out var expiry)
            && expiry.ToUniversalTime() <= _clock.GetUtcNow().UtcDateTime)
            Clear();
    }

    private string? ReadHostKey()
    {
        if (Enrolled || string.IsNullOrWhiteSpace(options.RepositoryKeyFile)) return null;
        return RunnerOptions.ReadOwnerOnlySecretFile(options.RepositoryKeyFile, RunnerOptions.RepositoryKeyFileVariable);
    }

    private void Report(string state, string detail)
    {
        if (state == _lastState) return;
        _lastState = state;
        log($"repository-credentials {detail}");
    }
}

/// <summary>
/// Points this process's Git at the generated config. Applied to every Git spawn
/// that keeps the host environment; a spawn with a cleared environment selects its
/// own credential, as review workspaces do.
/// </summary>
internal static class RepositoryCredentialRouting
{
    private static (string State, string Role, bool Enrolled)? _routing;
    private static RepositoryCredentialSync? _sync;

    /// <summary>Each role reads only its own folder, so a role sharing the state folder cannot change its access level.</summary>
    public static void Configure(string stateDir, string role, bool enrolled)
        => _routing = (Path.GetFullPath(stateDir), role, enrolled);

    public static string RepositoryUrl(string url, bool enrolled)
        => enrolled && GitHubRepositoryName.TryParse(url) is { } repository
            ? repository.AppCloneUrl
            : url;

    public static string RepositoryUrl(string url) => RepositoryUrl(url, _routing?.Enrolled == true);

    internal static void ConfigureScheduled(string? stateDir, string? role)
    {
        if (string.IsNullOrWhiteSpace(stateDir) || !Path.IsPathFullyQualified(stateDir))
            throw new ArgumentException("Scheduled Git requires the enrolled coding service's absolute RUNNER_STATE_DIR.");
        if (!string.IsNullOrWhiteSpace(role) && !string.Equals(role.Trim(), "coding", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Scheduled Git requires RUNNER_ROLE=coding.");
        Configure(stateDir, "coding", enrolled: true);
    }

    internal static async Task<ProcessResult> FetchScheduledAsync(string checkout, string remote, string reference,
        CancellationToken ct, bool isolateProcessGroup = false)
    {
        // Resolve an existing checkout's selected remote before using it. In
        // particular, it can still name an SSH URL from the previous release.
        if (_routing?.Enrolled == true)
        {
            var configured = await ProcessRunner.RunAsync("git", ["remote", "get-url", "--", remote], checkout, isolateProcessGroup: isolateProcessGroup, ct: ct);
            if (!configured.Success) return configured;
            remote = RepositoryUrl(configured.StdOut.Trim());
        }
        return await ProcessRunner.RunAsync("git", ["fetch", "--quiet", "--", remote, reference], checkout, isolateProcessGroup: isolateProcessGroup, ct: ct);
    }

    /// <summary>The daemon's renewal, so a refused push can ask for fresh tokens at once.</summary>
    public static void Attach(RepositoryCredentialSync? sync) => _sync = sync;

    /// <summary>Null in a process that renews no tokens.</summary>
    public static string? Generation => _sync?.Generation;

    public static string? AccessRefusal => _sync?.AccessRefusal;

    /// <summary>False when this process renews no tokens or holds none afterwards.</summary>
    public static Task<bool> RefreshAsync(CancellationToken ct) => _sync?.RefreshAsync(ct) ?? Task.FromResult(false);

    public static void Apply(IDictionary<string, string?> environment)
    {
        if (_routing is not { } routing) return;
        var config = RepositoryCredentialPaths.GitConfig(routing.State, routing.Role);
        var current = routing.Role is ("coding" or "integration" or "review")
            && RepositoryCredentialPaths.IsCurrent(routing.State, routing.Role, DateTime.UtcNow);
        if (routing.Enrolled)
            ApplyScoped(environment, current && File.Exists(config) ? config : null);
        else if (current && File.Exists(config))
            RepositoryGitCredentialFiles.Include(environment, config);
    }

    internal static void ApplyScoped(IDictionary<string, string?> environment, string? config, bool localOnly = false)
    {
        foreach (var name in environment.Keys.Where(name =>
            name.StartsWith("GIT_CONFIG", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("GIT_TRACE", StringComparison.OrdinalIgnoreCase)
            || name.Equals("GIT_CURL_VERBOSE", StringComparison.OrdinalIgnoreCase)
            || name.Equals("GIT_ASKPASS", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SSH_ASKPASS", StringComparison.OrdinalIgnoreCase)).ToArray())
            environment.Remove(name);

        var nullDevice = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        environment["GIT_CONFIG_GLOBAL"] = nullDevice;
        environment["NETRC"] = nullDevice;
        environment["GIT_ALLOW_PROTOCOL"] = localOnly ? "file" : "file:https:http:git";
        environment["GIT_TERMINAL_PROMPT"] = "0";
        (string Key, string Value)[] settings =
        [
            ("credential.helper", ""),
            ("core.askPass", ""),
            ("core.hooksPath", nullDevice),
            ("http.extraHeader", ""),
            ("http.cookieFile", ""),
            ("http.saveCookies", "false"),
            ("http.followRedirects", "false"),
            ("http.sslVerify", "true"),
            ("fetch.recurseSubmodules", "false"),
        ];
        for (var index = 0; index < settings.Length; index++)
        {
            environment[$"GIT_CONFIG_KEY_{index}"] = settings[index].Key;
            environment[$"GIT_CONFIG_VALUE_{index}"] = settings[index].Value;
        }
        environment["GIT_CONFIG_COUNT"] = settings.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (config is not null) RepositoryGitCredentialFiles.Include(environment, config);
        environment["GIT_CONFIG_NOSYSTEM"] = "1";
    }
}
