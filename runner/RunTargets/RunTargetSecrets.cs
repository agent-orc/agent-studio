using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner.RunTargets;

/// <summary>Reads one secret value by reference, on the run host, at the moment it is needed.</summary>
public interface IRunTargetSecretSource
{
    /// <returns>The value, or null when the reference is unknown for this project on this host.</returns>
    Task<string?> ReadAsync(string project, string secretRef, CancellationToken ct);
}

/// <summary>
/// The AGT-3176 host secret store with one root per project:
/// <c>&lt;root&gt;/&lt;project&gt;/&lt;secretRef&gt;</c>, where the project directory
/// is <see cref="RunTargetNames.SecretScope"/>. A reference resolves only
/// inside its own project's root, so one project cannot read another
/// project's secret by naming it. The secret provider of IP-6 replaces this
/// source without touching callers.
/// </summary>
public sealed class FileRunTargetSecretSource(string root) : IRunTargetSecretSource
{
    public async Task<string?> ReadAsync(string project, string secretRef, CancellationToken ct)
    {
        if (!RunTargetNames.IsSecretRef(secretRef) || RunTargetNames.SecretScope(project) is not { } scope) return null;
        var path = Path.Combine(root, scope, secretRef);
        if (!File.Exists(path)) return null;
        return (await File.ReadAllTextAsync(path, ct)).TrimEnd('\r', '\n');
    }
}

/// <summary>
/// Reads a credential Studio generated, such as a managed database password
/// (AGT-3877), by its <c>secret://</c> reference for one environment placed on this host.
/// </summary>
public interface IRunTargetCredentialSource
{
    /// <returns>The value, or null when Studio does not issue it to this host.</returns>
    /// <exception cref="HttpRequestException">Studio cannot be reached.</exception>
    Task<string?> ReadAsync(string project, string environmentId, string reference, CancellationToken ct);
}

public interface IRunTargetIdentitySource
{
    Task<string?> IssueAsync(string project, string environment, string artifact, CancellationToken ct);
}

internal sealed class RunTargetAppIdentity(IRunTargetIdentitySource? source, RunTargetSecretFiles files,
    TimeProvider clock, Action<string> log)
{
    internal async Task<bool> EnsureAsync(RunTargetAppState app, RunTargetSlot slot, CancellationToken ct)
    {
        var usable = false;
        try
        {
            if (!files.IsMemoryBacked()) return false;
            if (files.ReadIdentity(slot.ComposeProject) is { } current && Lifetime(current) is { } existing)
            {
                var now = clock.GetUtcNow();
                usable = existing.Issued <= now && now < existing.Expires;
                if (usable && now < existing.Issued + (existing.Expires - existing.Issued) / 2) return true;
            }

            var token = source is null ? null : await source.IssueAsync(app.Project, app.EnvironmentId, slot.Artifact, ct);
            if (token is not null && Lifetime(token) is { } next && next.Issued <= clock.GetUtcNow()
                && clock.GetUtcNow() < next.Expires)
            {
                files.WriteIdentity(slot.ComposeProject, token);
                return true;
            }
        }
        catch (Exception exception) when (!ct.IsCancellationRequested && exception is IOException or
            UnauthorizedAccessException or HttpRequestException or OperationCanceledException or CryptographicException or JsonException)
        {
            log($"run-target: {app.Project}/{app.EnvironmentId} identity refresh could not complete");
            return usable;
        }

        log($"run-target: {app.Project}/{app.EnvironmentId} identity refresh was refused or unavailable");
        return usable;
    }

    private static (DateTimeOffset Issued, DateTimeOffset Expires)? Lifetime(string token)
    {
        try
        {
            using var claims = HostedAppIdentityProtocol.ReadClaims(token);
            return HostedAppIdentityProtocol.ReadLifetime(claims.RootElement);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or
            InvalidOperationException or KeyNotFoundException or JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Keeps issued credentials in the agent's memory only, so a database or app
/// that crashes while Studio is unreachable can still be restarted. A refusal
/// from Studio drops the value. After an agent restart the cache is empty and
/// the first restart waits for Studio.
/// </summary>
public sealed class CachedRunTargetCredentials(IRunTargetCredentialSource inner, Action<string> log) : IRunTargetCredentialSource
{
    private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

    public async Task<string?> ReadAsync(string project, string environmentId, string reference, CancellationToken ct)
    {
        var key = project + "\n" + environmentId + "\n" + reference;
        try
        {
            var value = await inner.ReadAsync(project, environmentId, reference, ct);
            if (value is null) _values.TryRemove(key, out _);
            else _values[key] = value;
            return value;
        }
        catch (HttpRequestException ex) when (_values.TryGetValue(key, out var cached))
        {
            log($"run-target: Studio is unreachable ({ex.Message}); using the credential issued earlier for {reference}");
            return cached;
        }
    }
}

/// <summary>
/// Resolved secret values of one convergence step, keyed by reference. They
/// live in this object's memory until <see cref="RunTargetSecretFiles"/>
/// writes them to tmpfs; every diagnostic goes through <see cref="Mask"/>
/// before it is logged or reported.
/// </summary>
public sealed class RunTargetResolvedSecrets
{
    private const string Redacted = "[redacted]";
    private readonly string[] _values;

    private RunTargetResolvedSecrets(IReadOnlyDictionary<string, string> values, IReadOnlyList<string> missing,
        IEnumerable<string>? masked = null)
    {
        Values = values;
        Missing = missing;
        // Longest first, so a value that contains another is masked whole.
        _values = values.Values.Concat(masked ?? []).Where(value => value.Length >= 4).Distinct(StringComparer.Ordinal)
            .OrderByDescending(value => value.Length).ToArray();
    }

    /// <summary>Values that are not secret references, such as a database's password file.</summary>
    public static RunTargetResolvedSecrets FromValues(IReadOnlyDictionary<string, string> values) => new(values, []);

    /// <summary>
    /// These secrets plus more files, such as connection strings. <paramref name="masked"/>
    /// are values that appear inside them, like a password, and are masked as well.
    /// </summary>
    public RunTargetResolvedSecrets With(IReadOnlyDictionary<string, string> files, IEnumerable<string> masked)
    {
        var values = new Dictionary<string, string>(Values, StringComparer.Ordinal);
        foreach (var (name, value) in files) values[name] = value;
        return new(values, Missing, _values.Concat(masked));
    }

    public IReadOnlyDictionary<string, string> Values { get; }
    public IReadOnlyList<string> Missing { get; }

    public static async Task<RunTargetResolvedSecrets> ResolveAsync(
        IRunTargetSecretSource source, string project, IReadOnlyList<string> secretRefs, CancellationToken ct)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var secretRef in secretRefs)
        {
            var value = await source.ReadAsync(project, secretRef, ct);
            if (value is null) missing.Add(secretRef);
            else values[secretRef] = value;
        }
        return new(values, missing);
    }

    public string Mask(string text)
    {
        foreach (var value in _values)
            text = text.Replace(value, Redacted, StringComparison.Ordinal);
        return text;
    }
}

/// <summary>
/// Secret files of the running revisions, on a memory-backed file system
/// (<c>RUN_TARGET_SECRET_RUNTIME_DIR</c>). Compose mounts each file read-only
/// into the container, so Docker's container configuration stores the path
/// and never the value. Files exist only while their revision may run: they
/// are removed when the revision is stopped, discarded, or removed, and
/// written again before it starts. The host refuses to write them anywhere
/// that is not tmpfs or ramfs.
/// </summary>
public sealed class RunTargetSecretFiles(string root, Func<string, bool> isMemoryBacked)
{
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // The container user is not the agent's user, so the file is readable by
    // all; the 0700 directory keeps other host users out.
    private const UnixFileMode MountedFile = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    public string Root { get; } = Path.GetFullPath(root);

    public string Directory(string composeProject) => Path.Combine(Root, composeProject);

    public bool IsMemoryBacked() => isMemoryBacked(Root);

    public static string IdentityDirectory(string secretDirectory) => Path.Combine(secretDirectory, "identity");

    public string? ReadIdentity(string composeProject)
    {
        var path = Path.Combine(IdentityDirectory(Directory(composeProject)), RunTargetNames.IdentityFile);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public void WriteIdentity(string composeProject, string token)
    {
        CreatePrivateDirectory(Root);
        var revision = Directory(composeProject);
        CreatePrivateDirectory(revision);
        var identity = IdentityDirectory(revision);
        if (OperatingSystem.IsWindows()) System.IO.Directory.CreateDirectory(identity);
        else
        {
            const UnixFileMode mode = PrivateDirectory | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            System.IO.Directory.CreateDirectory(identity, mode);
            File.SetUnixFileMode(identity, mode);
        }
        // A directory bind presents the new inode to the app after the rename.
        // The temporary file lives outside that bind, on the same tmpfs.
        WriteFile(revision, Path.Combine(identity, RunTargetNames.IdentityFile), token);
    }

    public void Write(string composeProject, RunTargetResolvedSecrets resolved)
    {
        CreatePrivateDirectory(Root);
        var directory = Directory(composeProject);
        CreatePrivateDirectory(directory);
        foreach (var (secretRef, value) in resolved.Values)
            WriteFile(directory, Path.Combine(directory, secretRef), value);
    }

    private static void WriteFile(string stagingDirectory, string path, string value)
    {
        var temporary = Path.Combine(stagingDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = MountedFile;
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(new UTF8Encoding(false).GetBytes(value));
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, MountedFile);
            File.Move(temporary, path, true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void Remove(string composeProject)
    {
        var directory = Directory(composeProject);
        if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, recursive: true);
    }

    /// <summary>Read mounted values only while masking a diagnostic; never persist them.</summary>
    public IReadOnlyList<string> ValuesForMasking(string composeProject)
    {
        var directory = Directory(composeProject);
        if (!IsMemoryBacked() || !System.IO.Directory.Exists(directory)) return [];
        return System.IO.Directory.EnumerateFiles(directory).Select(File.ReadAllText).ToArray();
    }

    /// <summary>Production check: the longest mount point in /proc/self/mounts that contains the path.</summary>
    public static bool ProcMountsIsMemoryBacked(string path)
    {
        const string mounts = "/proc/self/mounts";
        return File.Exists(mounts) && IsMemoryBacked(path, File.ReadAllText(mounts));
    }

    public static bool IsMemoryBacked(string path, string mounts)
    {
        var target = Path.GetFullPath(path).TrimEnd('/') + "/";
        string? best = null;
        string? type = null;
        foreach (var line in mounts.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(' ');
            if (fields.Length < 3) continue;
            var mountPoint = fields[1].Replace("\\040", " ", StringComparison.Ordinal).TrimEnd('/') + "/";
            // A later mount on the same point hides the earlier one.
            if (!target.StartsWith(mountPoint, StringComparison.Ordinal) || best is not null && mountPoint.Length < best.Length)
                continue;
            best = mountPoint;
            type = fields[2];
        }
        return type is "tmpfs" or "ramfs";
    }

    private static void CreatePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(directory);
            return;
        }
        System.IO.Directory.CreateDirectory(directory, PrivateDirectory);
        File.SetUnixFileMode(directory, PrivateDirectory);
    }
}
