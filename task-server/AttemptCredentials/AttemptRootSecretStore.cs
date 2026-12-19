using System.Security.Cryptography;
using System.Text;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.RootKeys;

namespace AgentStudio.TaskServer.AttemptCredentials;

/// <summary>External vault adapters implement the same root-material boundary.</summary>
public interface IAttemptRootSecretStore
{
    Task<string?> ReadAsync(string name, CancellationToken ct);
    Task WriteAsync(string name, string value, CancellationToken ct);
    Task DeleteAsync(string name, CancellationToken ct);
    Task EnsureWritableAsync(CancellationToken ct);
}

/// <summary>Owner-keyed AES-GCM envelope storage. Older directly encrypted records remain readable.</summary>
public sealed class EncryptedAttemptRootSecretStore(string directory, string wrappingKeyFile) : IAttemptRootSecretStore
{
    internal const string MetadataFileName = "wrapping-key-metadata.json";
    private const int Overhead = 28;
    private const int WrappedSize = 32 + Overhead;
    private readonly object _gate = new();
    public RootKeyRotation Rotation { get; } = new(directory);
    public RootKeyMetadata Metadata { get; } = new(Path.Combine(directory, MetadataFileName));

    internal static EncryptedAttemptRootSecretStore FromOptions(TaskServerOptions options) =>
        new(DirectoryFor(options.ResolveDataDirectory()), options.AttemptCredentialWrappingKeyFile
            ?? Path.Combine(options.ResolveDataDirectory(), "unconfigured-attempt-wrap-key"));

    public static string DirectoryFor(string dataDirectory) => Path.Combine(dataDirectory, "attempt-root-secrets");

    private static string SafeName(string name)
    {
        if (name.Length is < 1 or > 120 || name.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_'))
            throw new ArgumentException("Invalid root-secret name.", nameof(name));
        return name;
    }

    internal static byte[] LoadKey(string path)
    {
        const string setting = "TaskServer:AttemptCredentialWrappingKeyFile";
        if (!File.Exists(path)) throw new InvalidOperationException($"Check the key file configured by {setting}. Restore the original key for an existing store.");
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) &
            (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) != 0)
            throw new InvalidOperationException($"Restrict the key file configured by {setting} to its service account (mode 0600).");
        var key = new byte[32];
        if (Convert.TryFromBase64String(File.ReadAllText(path).Trim(), key, out var length) && length == key.Length)
            return key;
        CryptographicOperations.ZeroMemory(key);
        throw new InvalidDataException($"The key file configured by {setting} must contain a base64-encoded 32-byte key.");
    }

    public static string Fingerprint(byte[] key) =>
        Convert.ToHexStringLower(SHA256.HashData([.. "agent-studio/attempt-wrap-id/v1|"u8, .. key]))[..16];

    public static string FingerprintFile(string path)
    {
        var key = LoadKey(path);
        try { return Fingerprint(key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public RootKeyStatusDto Status() => RootKeyMetadata.Inspect(RootKeyStatusDto.Attempts,
        Path.GetFileName(wrappingKeyFile) == "unconfigured-attempt-wrap-key" && !File.Exists(wrappingKeyFile)
            ? "File: TaskServer:AttemptCredentialWrappingKeyFile" : "File: " + Path.GetFullPath(wrappingKeyFile),
        () => FingerprintFile(wrappingKeyFile), Metadata);

    public Task<string?> ReadAsync(string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var path = Path.Combine(directory, SafeName(name) + ".enc");
            // On Unix File.Exists is also true for a link whose target is missing.
            if (!File.Exists(path) || File.ResolveLinkTarget(path, returnFinalTarget: true) is { Exists: false })
            {
                if (new FileInfo(path).LinkTarget is not null)
                    throw new IOException("Restore the missing target of the root-secret link.");
                return Task.FromResult<string?>(null);
            }
            var key = LoadKey(wrappingKeyFile);
            try
            {
                var bytes = Open(name, key, File.ReadAllBytes(Rotation.ResolveRead(path, Fingerprint(key))));
                try { return Task.FromResult<string?>(Encoding.UTF8.GetString(bytes)); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
    }

    public Task WriteAsync(string name, string value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            Rotation.RequireIdle();
            var path = Path.Combine(directory, SafeName(name) + ".enc");
            var key = LoadKey(wrappingKeyFile);
            var plaintext = Encoding.UTF8.GetBytes(value);
            try { RootKeyRotation.AtomicWrite(path, Seal(name, key, plaintext)); }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
                CryptographicOperations.ZeroMemory(key);
            }
        }
        return Task.CompletedTask;
    }

    public Task EnsureWritableAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            Rotation.RequireIdle();
            CryptographicOperations.ZeroMemory(LoadKey(wrappingKeyFile));
            var probe = Path.Combine(directory, ".write-check-" + Guid.NewGuid().ToString("N") + ".tmp");
            RootKeyRotation.AtomicWrite(probe, []);
            File.Delete(probe);
        }
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            Rotation.RequireIdle();
            File.Delete(Path.Combine(directory, SafeName(name) + ".enc"));
        }
        return Task.CompletedTask;
    }

    internal string[] RotationFiles() => Directory.Exists(directory)
        ? Directory.GetFiles(directory, "*.enc").Order(StringComparer.Ordinal).ToArray() : [];

    internal void PrepareRotation(string replacementPath, string expected, Action? checkpoint = null)
    {
        var next = LoadKey(replacementPath);
        try
        {
            var replacement = Fingerprint(next);
            if (!RootKeyRotation.Matches(expected, replacement))
                throw new InvalidOperationException("The replacement key file has a different fingerprint.");
            var current = LoadKey(wrappingKeyFile);
            try
            {
                Rotation.Prepare(Fingerprint(current), replacement, RotationFiles(), path =>
                    Rewrap(Name(path), File.ReadAllBytes(path), current, next),
                    (path, envelope) => Verify(path, envelope, next), checkpoint);
            }
            finally { CryptographicOperations.ZeroMemory(current); }
        }
        finally { CryptographicOperations.ZeroMemory(next); }
    }

    internal void FinishRotation(string expected, DateTimeOffset now, Action? checkpoint = null)
    {
        var key = LoadKey(wrappingKeyFile);
        try
        {
            var fingerprint = Fingerprint(key);
            if (!RootKeyRotation.Matches(expected, fingerprint))
                throw new InvalidOperationException("The configured key file has a different fingerprint.");
            Rotation.Finish(fingerprint, Metadata, now, (path, bytes) => Verify(path, bytes, key), checkpoint);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Copies and authenticates each captured envelope without exporting its plaintext.</summary>
    internal string? Capture(string destination)
    {
        lock (_gate)
        {
            Rotation.RequireIdle();
            var paths = RotationFiles();
            if (paths.Length == 0) return null;
            var key = LoadKey(wrappingKeyFile);
            try
            {
                foreach (var path in paths)
                {
                    var bytes = File.ReadAllBytes(path);
                    Verify(path, bytes, key);
                    RootKeyRotation.AtomicWrite(Path.Combine(destination, Path.GetFileName(path)), bytes);
                }
                return Fingerprint(key);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
    }

    internal void RequireReplaceableDirectory()
    {
        var keyFile = new FileInfo(wrappingKeyFile);
        var resolved = keyFile.LinkTarget is null ? null : keyFile.ResolveLinkTarget(returnFinalTarget: true);
        if (InsideRoot(keyFile.FullName) || resolved is not null && InsideRoot(resolved.FullName))
            throw new InvalidDataException("Place the attempt wrapping key outside the attempt root directory before restoring.");
    }

    private bool InsideRoot(string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal void VerifyBackup(string expected, string source)
    {
        var key = LoadKey(wrappingKeyFile);
        try
        {
            if (!RootKeyRotation.Matches(expected, Fingerprint(key)))
                throw new InvalidDataException("Install the attempt wrapping key matching the backup fingerprint before restore.");
            var files = Directory.GetFiles(source, "*.enc");
            if (files.Length == 0) throw new InvalidDataException("The backup names an attempt wrapping key but contains no attempt roots.");
            foreach (var path in files) Verify(path, File.ReadAllBytes(path), key);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void Verify(string path, byte[] contents, byte[] key) =>
        CryptographicOperations.ZeroMemory(Open(Name(path), key, contents));

    private static string Name(string path) => SafeName(Path.GetFileNameWithoutExtension(path));

    private static byte[] Rewrap(string name, byte[] envelope, byte[] current, byte[] replacement)
    {
        if (envelope is [1, ..])
        {
            var plaintext = Open(name, current, envelope);
            try { return Seal(name, replacement, plaintext); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        ValidateV2(envelope);
        var dataKey = Unwrap(name, current, envelope);
        try
        {
            var result = envelope.ToArray();
            Wrap(name, replacement, dataKey, result.AsSpan(1, WrappedSize));
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(dataKey); }
    }

    private static byte[] Seal(string name, byte[] key, byte[] plaintext)
    {
        var dataKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            var envelope = new byte[1 + WrappedSize + Overhead + plaintext.Length];
            envelope[0] = 2;
            Wrap(name, key, dataKey, envelope.AsSpan(1, WrappedSize));
            Encrypt(dataKey, plaintext, envelope.AsSpan(1 + WrappedSize), Encoding.UTF8.GetBytes(name));
            return envelope;
        }
        finally { CryptographicOperations.ZeroMemory(dataKey); }
    }

    private static byte[] Open(string name, byte[] key, byte[] envelope)
    {
        if (envelope.Length >= 1 + Overhead && envelope[0] == 1)
            return Decrypt(key, envelope.AsSpan(1), Encoding.UTF8.GetBytes(name));
        ValidateV2(envelope);
        var dataKey = Unwrap(name, key, envelope);
        try { return Decrypt(dataKey, envelope.AsSpan(1 + WrappedSize), Encoding.UTF8.GetBytes(name)); }
        finally { CryptographicOperations.ZeroMemory(dataKey); }
    }

    private static void ValidateV2(byte[] envelope)
    {
        if (envelope.Length < 1 + WrappedSize + Overhead || envelope[0] != 2)
            throw new InvalidDataException("Invalid root-secret envelope.");
    }

    private static byte[] DeriveWrapKey(byte[] key) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, info: "agent-studio/attempt-root-wrap/v2"u8.ToArray());

    private static void Wrap(string name, byte[] key, byte[] dataKey, Span<byte> envelope)
    {
        var derived = DeriveWrapKey(key);
        try { Encrypt(derived, dataKey, envelope, Encoding.UTF8.GetBytes(name)); }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }

    private static byte[] Unwrap(string name, byte[] key, byte[] envelope)
    {
        var derived = DeriveWrapKey(key);
        try { return Decrypt(derived, envelope.AsSpan(1, WrappedSize), Encoding.UTF8.GetBytes(name)); }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }

    private static void Encrypt(byte[] key, byte[] plaintext, Span<byte> envelope, byte[] context)
    {
        RandomNumberGenerator.Fill(envelope[..12]);
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(envelope[..12], plaintext, envelope[Overhead..], envelope.Slice(12, 16), context);
    }

    private static byte[] Decrypt(byte[] key, ReadOnlySpan<byte> envelope, byte[] context)
    {
        var plaintext = new byte[envelope.Length - Overhead];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(envelope[..12], envelope[Overhead..], envelope.Slice(12, 16), plaintext, context);
            return plaintext;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }
}
