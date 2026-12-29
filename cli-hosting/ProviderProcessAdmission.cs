using System.Security.Cryptography;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.CliHosting;

/// <summary>Host-local process admission. OS file handles release reservations when a worker exits.</summary>
public sealed class ProviderProcessAdmission(string codexHome, string claudeHome, TimeProvider? clock = null, int codexLimit = 3)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    public const int ClaudeHeavyLimit = 6;
    public const int ClaudeChatLimit = 20;
    public const string CodexBusy = "codex-sign-in-busy";
    public const string ClaudeBusy = "claude-parallel-cap";

    public const string CodexLimitSetting = "RUNNER_CODEX_RUNS_PER_SIGN_IN";

    public static int ParseCodexLimit(string? value)
    {
        if (value is null) return 3;
        if (int.TryParse(value, out var limit) && limit is >= 1 and <= 6) return limit;
        throw new ArgumentException("Expected an integer from 1 to 6.", CodexLimitSetting);
    }

    public static ProviderProcessAdmission ForHost(string? userHome = null)
    {
        var home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new(
            (userHome is null ? Environment.GetEnvironmentVariable("CODEX_HOME") : null) ?? Path.Combine(home, ".codex"),
            (userHome is null ? Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") : null) ?? Path.Combine(home, ".claude"),
            codexLimit: ParseCodexLimit(Environment.GetEnvironmentVariable(CodexLimitSetting)));
    }

    private string PoolDirectory => codexHome.TrimEnd(Path.DirectorySeparatorChar) + "-sign-ins";

    public string EntryOne => Directory.Exists(Path.Combine(PoolDirectory, "1"))
        ? Path.Combine(PoolDirectory, "1") : codexHome;

    public void MigrateLegacyCodexHome()
    {
        // Preserve the native CLI path by linking the whole directory. Native
        // atomic auth.json replacements then remain visible to legacy chat.
        var entry = Path.Combine(PoolDirectory, "1");
        if (!Directory.Exists(codexHome) && !Directory.Exists(entry)) return;
        CreatePrivateDirectory(PoolDirectory);
        using var migration = TryLock(Path.Combine(PoolDirectory, ".migration.lock"));
        if (migration is null || new DirectoryInfo(codexHome).LinkTarget is not null) return;
        if (Directory.Exists(codexHome) && !Directory.Exists(entry))
            Directory.Move(codexHome, entry);
        if (!Directory.Exists(entry)) CreatePrivateDirectory(entry);
        if (Directory.Exists(codexHome)) return;
        try { Directory.CreateSymbolicLink(codexHome, entry); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A host without directory-link privileges keeps its legacy
            // home as entry one. No credential is copied.
            Directory.Move(entry, codexHome);
        }
    }

    public IReadOnlyList<(int Id, string Home)> CodexHomes()
    {
        var first = EntryOne;
        return new[] { (Id: 1, Home: first) }.Concat((Directory.Exists(PoolDirectory)
            ? Directory.EnumerateDirectories(PoolDirectory) : [])
            .Select(path => (Id: int.TryParse(Path.GetFileName(path), out var number) ? number : 0, Home: path))
            .Where(item => item.Id > 1).OrderBy(item => item.Id)).ToArray();
    }

    /// <summary>Zero requests a new entry. Positive identifiers renew an existing entry.</summary>
    public ProviderProcessLease? ReserveCodexSignIn(int entryId)
    {
        string home;
        if (entryId == 0)
        {
            CreatePrivateDirectory(PoolDirectory);
            using var creation = TryLock(Path.Combine(PoolDirectory, ".create.lock"));
            if (creation is null) return null;
            entryId = CodexHomes().Max(entry => entry.Id) + 1;
            home = Path.GetFullPath(Path.Combine(PoolDirectory, entryId.ToString()));
            // The inventory reads numeric folders. Publish only a fully seeded home.
            var staging = CreatePrivateDirectory(Path.Combine(PoolDirectory, $".creating-{Guid.NewGuid():N}"));
            try
            {
                var config = Path.Combine(EntryOne, "config.toml");
                if (File.Exists(config)) File.Copy(config, Path.Combine(staging.FullName, "config.toml"));
                Directory.Move(staging.FullName, home);
            }
            finally
            {
                if (staging.Exists) staging.Delete(recursive: true);
            }
        }
        else
        {
            home = CodexHomes().FirstOrDefault(entry => entry.Id == entryId).Home
                ?? throw new ArgumentException("Unknown Codex sign-in entry.", nameof(entryId));
        }
        CreatePrivateDirectory(home);
        var handles = new List<FileStream>();
        try
        {
            for (var index = 0; index < codexLimit; index++)
            {
                var handle = TryPlace(home, index);
                if (handle is null) return null;
                handles.Add(handle);
            }
            return new ProviderProcessLease(home, null, exclusiveHandles: handles);
        }
        finally
        {
            if (handles.Count != codexLimit)
                foreach (var handle in handles) handle.Dispose();
        }
    }

    private static FileStream? TryPlace(string home, int index)
        => TryLock(Path.Combine(home, index == 0 ? ".studio-heavy.lock" : $".studio-heavy-{index + 1}.lock"));

    private int CountUsed(string home)
    {
        if (!Directory.Exists(home)) return 0;
        return Enumerable.Range(0, codexLimit).Count(index =>
        {
            using var available = TryPlace(home, index);
            return available is null;
        });
    }

    public IReadOnlyList<CodexSignInState> CodexInventory()
        => CodexHomes().Select(entry => new CodexSignInState(entry.Id, IsSignedIn(entry.Home),
            CountUsed(entry.Home), codexLimit)).ToArray();

    public ProviderProcessLease? TryCodexProbe(int id)
    {
        var home = CodexHomes().FirstOrDefault(entry => entry.Id == id).Home;
        return home is null || !File.Exists(Path.Combine(home, "auth.json")) ? null : TryOnePlace(home, id);
    }

    private ProviderProcessLease? TryOnePlace(string home, int id)
    {
        for (var index = 0; index < codexLimit; index++)
        {
            var handle = TryPlace(home, index);
            if (handle is not null) return new(home, handle, codexId: id);
        }
        return null;
    }

    /// <param name="maximumWait">
    /// AGT-5481: the longest wait before <see cref="ProviderProcessWaitExpiredException"/>. Null waits without a limit.
    /// </param>
    public async Task<ProviderProcessLease> AcquireAsync(string provider, bool heavy,
        Action<string>? waiting, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task>? renewWait = null, TimeSpan? maximumWait = null)
    {
        if (provider == "codex" && !heavy) return new(EntryOne, null);
        if (provider is not ("codex" or "claude")) return new(null, null);
        string? reported = null;
        var nextRenewal = DateTimeOffset.MinValue;
        var started = _clock.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lease = provider == "codex" ? TryCodex() : TryClaude(heavy);
            if (lease is not null) return lease;
            var reason = provider == "codex"
                ? CodexHomes().Any(entry => IsSignedIn(entry.Home)) ? CodexBusy : "codex-sign-in-required"
                : heavy ? ClaudeBusy : "claude-chat-cap";
            if (reason != reported)
            {
                waiting?.Invoke(reason);
                reported = reason;
                nextRenewal = DateTimeOffset.MinValue;
            }
            if (maximumWait is { } limit && _clock.GetElapsedTime(started) >= limit)
                throw new ProviderProcessWaitExpiredException(reason, limit);
            if (renewWait is not null && _clock.GetUtcNow() >= nextRenewal)
            {
                await renewWait(reason, cancellationToken);
                nextRenewal = _clock.GetUtcNow().AddSeconds(5);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), _clock, cancellationToken);
        }
    }

    private ProviderProcessLease? TryCodex()
    {
        if (!Directory.Exists(codexHome) && !Directory.Exists(PoolDirectory)) return null;
        CreatePrivateDirectory(PoolDirectory);
        using var gate = TryLock(Path.Combine(PoolDirectory, ".admission.lock"));
        if (gate is null) return null;
        // CodexHomes is ordered by entry number. Stable sorting breaks ties in that order.
        foreach (var (id, home) in CodexHomes().Where(entry => IsSignedIn(entry.Home))
                     .OrderBy(entry => CountUsed(entry.Home)))
        {
            var lease = TryOnePlace(home, id);
            if (lease is null) continue;
            if (IsSignedIn(home)) return lease;
            lease.Dispose();
        }
        return null;
    }

    public static bool IsSignedIn(string home)
    {
        var auth = Path.Combine(home, "auth.json");
        if (!File.Exists(auth)) return false;
        var invalid = Path.Combine(home, ".studio-sign-in-invalid");
        try
        {
            return !File.Exists(invalid) || !string.Equals(File.ReadAllText(invalid), CredentialDigest(auth), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void MarkInvalid(string home, string digest)
    {
        var marker = Path.Combine(home, ".studio-sign-in-invalid");
        var temporary = marker + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, digest);
            File.Move(temporary, marker, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>A launch snapshot. Only the entry number and fixed outcomes reach logs.</summary>
    public sealed class CodexCredential(string home, int id)
    {
        private readonly string _atStart = CredentialDigest(Path.Combine(home, "auth.json"));

        public bool ShouldRetry(int exitCode, string stdout, string stderr, bool mayRetry, Action<string> log)
            => exitCode != 0 && ProviderAccessClassifier.ClassifyRun(exitCode, stdout, stderr).Kind
                == ProviderAccessEvidenceKind.AuthenticationFailure && HandleFailure(mayRetry, log);

        internal enum Recovery { Missing, Invalidate, Retry, Renewed }

        internal static Recovery DecideRecovery(string atStart, string? current, bool mayRetry)
            => current switch
            {
                null => Recovery.Missing,
                _ when current == atStart => Recovery.Invalidate,
                _ when mayRetry => Recovery.Retry,
                _ => Recovery.Renewed,
            };

        public bool HandleFailure(bool mayRetry, Action<string> log)
        {
            string? current;
            try { current = CredentialDigest(Path.Combine(home, "auth.json")); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { current = null; }

            var recovery = DecideRecovery(_atStart, current, mayRetry);
            // Persist only the failed generation even if a refresh races this write.
            if (recovery == Recovery.Invalidate) MarkInvalid(home, _atStart);
            var outcome = recovery switch
            {
                Recovery.Missing => "missing after authentication failure",
                Recovery.Invalidate => "unchanged after authentication failure, marked invalid",
                Recovery.Retry => "renewed after authentication failure, retrying once",
                Recovery.Renewed => "renewed after authentication failure, no further retry",
                _ => throw new ArgumentOutOfRangeException(nameof(recovery)),
            };
            log($"Codex sign-in {id}: credential {outcome}.");
            return recovery == Recovery.Retry;
        }
    }

    private static string CredentialDigest(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private ProviderProcessLease? TryClaude(bool heavy)
    {
        var directory = Path.Combine(claudeHome, ".studio-process-slots");
        Directory.CreateDirectory(directory);
        using var gate = TryLock(Path.Combine(directory, "admission.lock"));
        if (gate is null) return null;
        var limit = heavy ? ClaudeHeavyLimit : ClaudeChatLimit;
        var prefix = heavy ? "heavy" : "chat";
        if (heavy)
        {
            var promoted = Enumerable.Range(0, ClaudeChatLimit).Count(index =>
            {
                using var free = TryLock(Path.Combine(directory, $"promoted-{index}.lock"));
                return free is null;
            });
            var active = Enumerable.Range(0, ClaudeHeavyLimit).Count(index =>
            {
                using var free = TryLock(Path.Combine(directory, $"heavy-{index}.lock"));
                return free is null;
            });
            if (active + promoted >= ClaudeHeavyLimit) return null;
        }
        for (var index = 0; index < limit; index++)
        {
            var handle = TryLock(Path.Combine(directory, $"{prefix}-{index}.lock"));
            if (handle is null) continue;
            var promotionPath = heavy ? null : Path.Combine(directory, $"promoted-{index}.lock");
            return new(claudeHome, handle, promotionPath);
        }
        return null;
    }

    private static DirectoryInfo CreatePrivateDirectory(string path)
        => OperatingSystem.IsWindows() ? Directory.CreateDirectory(path)
            : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    internal static FileStream? TryLock(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException("Provider process reservation file is linked.");
        try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
}

/// <summary>The wait for a provider process slot reached its limit; no process started.</summary>
public sealed class ProviderProcessWaitExpiredException(string reason, TimeSpan limit)
    : Exception($"No free provider sign-in after {limit.TotalMinutes:0.##} minutes: {reason}")
{
    public string Reason { get; } = reason;
}

public sealed record CodexSignInState(int Id, bool SignedIn, int PlacesInUse, int PlaceLimit)
{
    public bool Full => PlacesInUse == PlaceLimit;
}

public sealed class ProviderProcessLease(string? sourceHome, FileStream? handle, string? promotionPath = null,
    IReadOnlyList<FileStream>? exclusiveHandles = null, int? codexId = null) : IDisposable
{
    private FileStream? _promotion;
    public string? SourceHome { get; } = sourceHome;

    public ProviderProcessAdmission.CodexCredential? CaptureCodexCredential()
        => codexId is { } id ? new(SourceHome!, id) : null;

    // Called by the chat process owner when its turn becomes heavy. The chat
    // retains its own slot and never competes for one of the six heavy slots.
    public void Promote()
    {
        if (promotionPath is null || _promotion is not null) return;
        // Synchronize the promotion with the heavy admission snapshot.
        var gatePath = Path.Combine(Path.GetDirectoryName(promotionPath)!, "admission.lock");
        FileStream? gate;
        while ((gate = ProviderProcessAdmission.TryLock(gatePath)) is null) Thread.Sleep(10);
        using (gate)
            _promotion = File.Open(promotionPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public void Dispose()
    {
        _promotion?.Dispose();
        handle?.Dispose();
        if (exclusiveHandles is not null)
            foreach (var reservation in exclusiveHandles) reservation.Dispose();
    }
}
