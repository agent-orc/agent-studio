using System.Collections.Concurrent;
using System.Security.Cryptography;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.CliHosting;

/// <summary>Host-local process admission. OS file handles release reservations when a worker exits.</summary>
public sealed class ProviderProcessAdmission(string codexHome, string claudeHome, TimeProvider? clock = null,
    int codexLimit = ProviderProcessAdmission.RecommendedCodexRunsPerSignIn, Action<string>? log = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Action<string> _log = log ?? Console.Error.WriteLine;
    private readonly ConcurrentDictionary<int, bool> _reportedLinkFailures = new();

    /// <summary>
    /// The limit this instance admits with now. <see cref="ForHost"/> replaces this with a
    /// closure that re-reads <see cref="ResolveCodexLimit"/> on every call, so a long-lived
    /// instance (an <see cref="AcquireAsync"/> wait loop, or one explicitly passed between
    /// callers) picks up a changed adoption without a restart. A directly constructed instance
    /// (tests) keeps the fixed value it was given.
    /// </summary>
    private Func<int> _resolveCodexLimit = () => codexLimit;

    public DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    public const int ClaudeHeavyLimit = 6;
    public const int ClaudeChatLimit = 20;
    public const string CodexBusy = "codex-sign-in-busy";
    public const string ClaudeBusy = "claude-parallel-cap";

    public const string CodexLimitSetting = "RUNNER_CODEX_RUNS_PER_SIGN_IN";

    /// <summary>AGT-5789: the recommendation applied when Studio and the host variable both make no choice.</summary>
    public const int RecommendedCodexRunsPerSignIn = 3;

    public const int MaximumCodexLimit = 6;

    /// <summary>
    /// AGT-5789: the file inside the sign-in pool a runner writes the value Studio adopted into, so
    /// every process that shares the pool (including one already running) reads the same limit on its
    /// next admission decision without a restart. Its absence means "no choice": fall back to
    /// <see cref="CodexLimitSetting"/>, then to <see cref="RecommendedCodexRunsPerSignIn"/>.
    /// </summary>
    public const string AdoptedRunsPerSignInFile = ".studio-adopted-codex-runs-per-sign-in";

    private static readonly ConcurrentDictionary<string, bool> _reportedAdoptionFileFailures = new();

    /// <summary>Lets a test observe or interrupt a replacement before its rename.</summary>
    internal Action? BeforeCredentialPublishForTests { get; init; }

    public static int ParseCodexLimit(string? value)
    {
        if (value is null) return RecommendedCodexRunsPerSignIn;
        if (int.TryParse(value, out var limit) && limit is >= 1 and <= MaximumCodexLimit) return limit;
        throw new ArgumentException("Expected an integer from 1 to 6.", CodexLimitSetting);
    }

    /// <summary>The CODEX_HOME this host resolves to; shared by <see cref="ForHost"/> and the
    /// runner's adoption writer so both agree on where the sign-in pool lives.</summary>
    public static string ResolveCodexHome(string? userHome = null)
    {
        var home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return (userHome is null ? Environment.GetEnvironmentVariable("CODEX_HOME") : null) ?? Path.Combine(home, ".codex");
    }

    public static ProviderProcessAdmission ForHost(string? userHome = null, Action<string>? log = null)
    {
        var home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var codexHome = ResolveCodexHome(userHome);
        var resolvedLog = log ?? Console.Error.WriteLine;
        var envValue = Environment.GetEnvironmentVariable(CodexLimitSetting);
        var admission = new ProviderProcessAdmission(
            codexHome,
            (userHome is null ? Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") : null) ?? Path.Combine(home, ".claude"),
            log: log)
        {
            // Every admission decision re-reads the pool file through this closure (not a value
            // captured once here), so an instance kept alive across polls - an AcquireAsync wait
            // loop, or one explicitly passed between callers - still sees a lowered limit.
            _resolveCodexLimit = () => ResolveCodexLimit(codexHome, envValue, resolvedLog),
        };
        return admission;
    }

    /// <summary>
    /// The limit this host admits with now: the value Studio last adopted into the pool, else the
    /// host's own <see cref="CodexLimitSetting"/>, else the recommendation. Re-read on every call so an
    /// already-running process picks up a changed adoption without a restart.
    /// </summary>
    private static int ResolveCodexLimit(string codexHome, string? envValue, Action<string> log)
    {
        var path = AdoptedRunsPerSignInPath(codexHome);
        try
        {
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path).Trim();
                if (int.TryParse(text, out var adopted) && adopted is >= 1 and <= MaximumCodexLimit)
                    return adopted;
                if (_reportedAdoptionFileFailures.TryAdd(path, true))
                    log($"Codex runs-per-sign-in: the adopted value file is invalid ({AdoptedRunsPerSignInFile}); falling back.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_reportedAdoptionFileFailures.TryAdd(path, true))
                log($"Codex runs-per-sign-in: the adopted value file could not be read ({ex.GetType().Name}); falling back.");
        }
        return ParseCodexLimit(envValue);
    }

    private static string PoolDirectoryFor(string codexHome) => codexHome.TrimEnd(Path.DirectorySeparatorChar) + "-sign-ins";

    public static string AdoptedRunsPerSignInPath(string codexHome) => Path.Combine(PoolDirectoryFor(codexHome), AdoptedRunsPerSignInFile);

    /// <summary>
    /// AGT-5789: the runner calls this after adopting a poll-delivered value (or "no choice", as
    /// <paramref name="limit"/> null) so every process sharing this sign-in pool uses it without a
    /// restart. Written with an atomic replace; "no choice" removes the file. Returns whether the
    /// pool file now reflects <paramref name="limit"/>, so a caller that only records adoption on
    /// success retries a failed write or delete on its next poll instead of skipping it forever.
    /// </summary>
    public static bool WriteAdoptedRunsPerSignIn(string codexHome, int? limit)
    {
        var path = AdoptedRunsPerSignInPath(codexHome);
        if (limit is null)
        {
            try { File.Delete(path); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
        try
        {
            CreatePrivateDirectory(PoolDirectoryFor(codexHome));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, limit.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        return true;
    }

    private string PoolDirectory => PoolDirectoryFor(codexHome);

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
        SeparateCodexCredential(entryId, home);
        var handles = new List<FileStream>();
        try
        {
            // Creation and renewal reserve every one of the six places, independent of the current
            // limit, so a place a run still holds above a lowered limit refuses the renewal too.
            for (var index = 0; index < MaximumCodexLimit; index++)
            {
                var handle = TryPlace(home, index);
                if (handle is null) return null;
                handles.Add(handle);
            }
            return new ProviderProcessLease(home, null, exclusiveHandles: handles);
        }
        finally
        {
            if (handles.Count != MaximumCodexLimit)
                foreach (var handle in handles) handle.Dispose();
        }
    }

    /// <summary>
    /// Runner start: give every entry whose <c>auth.json</c> still has hard links from task homes a
    /// file of its own. An entry in use is left for the next start of a process.
    /// </summary>
    public void SeparateCodexCredentials()
    {
        foreach (var (id, home) in CodexHomes())
            if (Directory.Exists(home)) SeparateCodexCredential(id, home);
    }

    /// <summary>
    /// Replaces a hard-linked credential only while this call holds all places of the entry. A
    /// process from before the update can run on a task home with a hard link to the old file. It
    /// holds a place, so its file stays shared with the entry until it ends: it keeps its access,
    /// and a token it refreshes is still the token of the entry. Later, unused homes keep the old
    /// file. Their copy is never read back, and a reused home is linked to the entry again.
    /// </summary>
    private void SeparateCodexCredential(int id, string home)
    {
        var places = new List<FileStream>();
        try
        {
            var auth = SharedCredentialFile.Resolve(Path.Combine(home, "auth.json"));
            var temporary = SharedCredentialFile.TemporaryPath(auth);
            if (SharedCredentialFile.CountLinks(auth) <= 1 && !File.Exists(temporary)) return;
            // A worker started under a higher limit can hold a place above the present one.
            for (var index = 0; index < MaximumCodexLimit; index++)
                if (TryPlace(home, index) is { } place) places.Add(place);
            var before = SharedCredentialFile.CountLinks(auth);
            var separation = DecideSeparation(before, places.Count);
            if (separation == Separation.Wait) return;
            File.Delete(temporary);
            if (separation == Separation.RemoveLeftover) return;
            if (SharedCredentialFile.TryReplaceWithOwnFile(auth, BeforeCredentialPublishForTests))
                _log($"Codex sign-in {id}: auth.json now has a file of its own, hard links before {before}, after {SharedCredentialFile.CountLinks(auth)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The rename is the only change to auth.json, so the entry has a complete file on every
            // path. The next start of a process repeats the check.
            if (_reportedLinkFailures.TryAdd(id, true))
                _log($"Codex sign-in {id}: the hard-link check of auth.json did not finish ({ex.GetType().Name}).");
        }
        finally
        {
            foreach (var place in places) place.Dispose();
        }
    }

    internal enum Separation { Wait, RemoveLeftover, Replace }

    /// <summary>
    /// A replacement holds all places. With at least one place in hand no other replacement runs,
    /// so a temporary file is the rest of an interrupted one.
    /// </summary>
    internal static Separation DecideSeparation(uint links, int heldPlaces)
        => heldPlaces switch
        {
            0 => Separation.Wait,
            MaximumCodexLimit when links > 1 => Separation.Replace,
            _ => Separation.RemoveLeftover,
        };

    private static FileStream? TryPlace(string home, int index)
        => TryLock(Path.Combine(home, index == 0 ? ".studio-heavy.lock" : $".studio-heavy-{index + 1}.lock"));

    // Always counts over every one of the six places, independent of the current limit: a limit
    // that fell leaves runs still holding places at or above it, and those must still be counted.
    private int CountUsed(string home)
    {
        if (!Directory.Exists(home)) return 0;
        return Enumerable.Range(0, MaximumCodexLimit).Count(index =>
        {
            using var available = TryPlace(home, index);
            return available is null;
        });
    }

    public IReadOnlyList<CodexSignInState> CodexInventory()
        => CodexHomes().Select(entry => new CodexSignInState(entry.Id, IsSignedIn(entry.Home),
            CountUsed(entry.Home), _resolveCodexLimit())).ToArray();

    public ProviderProcessLease? TryCodexProbe(int id)
    {
        var home = CodexHomes().FirstOrDefault(entry => entry.Id == id).Home;
        if (home is null || !File.Exists(Path.Combine(home, "auth.json"))) return null;
        CreatePrivateDirectory(PoolDirectory);
        // Same admission lock as TryCodex, so a probe and a claim (or two probes) never both
        // read CountUsed below the limit and then lock different low places, overshooting it.
        using var gate = TryLock(Path.Combine(PoolDirectory, ".admission.lock"));
        return gate is null ? null : TryOnePlace(home, id);
    }

    private ProviderProcessLease? TryOnePlace(string home, int id)
    {
        SeparateCodexCredential(id, home);
        // A new run starts only while fewer places (over all six) are in use than the limit
        // allows. Since fewer than limit places are held in total, one of the low-indexed
        // places below limit must be free (pigeonhole), so the loop below always finds one.
        // Callers hold the admission lock, so this check-then-act is not racing another caller.
        var limit = _resolveCodexLimit();
        if (CountUsed(home) >= limit) return null;
        for (var index = 0; index < limit; index++)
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
        Func<string, CancellationToken, Task>? renewWait = null, TimeSpan? maximumWait = null,
        bool reviewAspect = false)
    {
        if (provider == "codex" && !heavy) return new(EntryOne, null);
        if (provider is not ("codex" or "claude")) return new(null, null);
        FileStream? priority = null;
        try
        {
            string? reported = null;
            var nextRenewal = DateTimeOffset.MinValue;
            var started = _clock.GetTimestamp();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (provider == "codex" && reviewAspect && priority is null)
                    priority = await RegisterReviewAsync(cancellationToken);
                var lease = provider == "codex" ? TryCodex(reviewAspect) : TryClaude(heavy);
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
        finally { priority?.Dispose(); }
    }

    private string AdmissionPath => Path.Combine(PoolDirectory, ".admission.lock");
    private string ReviewWaitPath => Path.Combine(PoolDirectory, ".review-wait.lock");

    // Publish priority before competing for admission, even when another worker
    // holds the gate. Multiple reviews can hold this handle until they get a place.
    private async Task<FileStream> RegisterReviewAsync(CancellationToken cancellationToken)
    {
        CreatePrivateDirectory(PoolDirectory);
        if (new FileInfo(ReviewWaitPath).LinkTarget is not null)
            throw new IOException("Provider process reservation file is linked.");
        while (true)
        {
            using var gate = TryLock(AdmissionPath);
            try
            {
                return File.Open(ReviewWaitPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            }
            catch (IOException) when (gate is null)
            {
                // A card can briefly hold the exclusive check under the gate.
                await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
            }
        }
    }

    private ProviderProcessLease? TryCodex(bool reviewAspect)
    {
        if (!Directory.Exists(codexHome) && !Directory.Exists(PoolDirectory)) return null;
        CreatePrivateDirectory(PoolDirectory);
        using var gate = TryLock(AdmissionPath);
        if (gate is null) return null;
        if (!reviewAspect && File.Exists(ReviewWaitPath))
        {
            using var turn = TryLock(ReviewWaitPath);
            if (turn is null) return null;
        }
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
    // AGT-5789: a limit lowered on this host can leave more places in use than the new limit
    // allows for a while. That state is still reported busy, never as an invalid negative free count.
    public bool Full => PlacesInUse >= PlaceLimit;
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
