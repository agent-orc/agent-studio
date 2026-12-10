using System.Security.Cryptography;
using System.Text.Json;

namespace AgentStudio.TaskServer.RootKeys;

/// <summary>Offline rotation with a verified staging set and a resumable cutover.</summary>
public sealed class RootKeyRotation(string root)
{
    public const string LockFileName = ".root-key-maintenance.lock";
    private const string JournalName = ".root-key-rotation.json";
    public const string StageName = ".root-key-rotation-stage";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string Journal => Path.Combine(root, JournalName);
    private string Stage => Path.Combine(root, StageName);

    public static bool Matches(string? expected, string actual) =>
        expected?.Length == 16 && expected.All(char.IsAsciiHexDigit)
        && string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

    public static FileStream Lock(string root, bool exclusive = true)
    {
        Directory.CreateDirectory(root);
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite,
            Share = exclusive ? FileShare.None : FileShare.ReadWrite,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(root, LockFileName), options);
    }

    public void RequireIdle()
    {
        if (File.Exists(Journal))
            throw new InvalidOperationException("Root key rotation is pending. Finish the offline rotation before starting writers.");
    }

    public string ResolveRead(string path, string fingerprint)
    {
        if (!File.Exists(Journal)) return path;
        var pending = ReadJournal();
        if (pending.NewFingerprint != fingerprint) return path;
        var relative = Path.GetRelativePath(root, path);
        return pending.Files.ContainsKey(relative) ? Path.Combine(Stage, relative) : path;
    }

    public void Prepare(string current, string replacement, IEnumerable<string> paths,
        Func<string, byte[]> transform, Action<string, byte[]> verify, Action? checkpoint = null)
    {
        if (File.Exists(Journal))
        {
            var pending = ReadJournal();
            if (pending.NewFingerprint != replacement ||
                (pending.OldFingerprint != current && pending.NewFingerprint != current))
                throw new InvalidOperationException("Resume with the fingerprints of the pending rotation.");
            VerifyStage(pending.Files, verify, checkpoint);
            return;
        }
        if (current == replacement)
            throw new InvalidOperationException("The replacement fingerprint matches the current key.");
        if (Directory.Exists(Stage)) Directory.Delete(Stage, recursive: true);
        checkpoint?.Invoke();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var relative = Path.GetRelativePath(root, path);
            var contents = transform(path);
            AtomicWrite(Path.Combine(Stage, relative), contents);
            files.Add(relative, Digest(contents));
            checkpoint?.Invoke();
        }
        VerifyStage(files, verify, checkpoint);
        AtomicWrite(Journal, JsonSerializer.SerializeToUtf8Bytes(new Pending(current, replacement, files), Json));
        checkpoint?.Invoke();
    }

    public void Finish(string current, RootKeyMetadata metadata, DateTimeOffset now,
        Action<string, byte[]> verify, Action? checkpoint = null)
    {
        if (File.Exists(Journal))
        {
            var pending = ReadJournal();
            if (pending.NewFingerprint != current)
                throw new InvalidOperationException("Configure the verified replacement key before finishing rotation.");
            VerifyStage(pending.Files, verify, checkpoint);
            foreach (var (relative, hash) in pending.Files)
            {
                var path = Path.Combine(root, relative);
                AtomicWrite(path, ReadVerified(relative, hash));
                var contents = File.ReadAllBytes(path);
                if (Digest(contents) != hash) throw new InvalidDataException("A promoted file failed its rotation checksum.");
                verify(path, contents);
                checkpoint?.Invoke();
            }
            metadata.RecordGeneration(current, now, rotated: true);
            checkpoint?.Invoke();
            File.Delete(Journal);
            checkpoint?.Invoke();
        }
        else if (!metadata.HasRotation(current))
        {
            throw new InvalidOperationException("No verified rotation exists for this fingerprint.");
        }
        if (Directory.Exists(Stage)) Directory.Delete(Stage, recursive: true);
        checkpoint?.Invoke();
    }

    private void VerifyStage(Dictionary<string, string> files, Action<string, byte[]> verify, Action? checkpoint)
    {
        foreach (var (relative, hash) in files)
        {
            verify(Path.Combine(root, relative), ReadVerified(relative, hash));
            checkpoint?.Invoke();
        }
    }

    private byte[] ReadVerified(string relative, string hash)
    {
        var path = Path.GetFullPath(Path.Combine(Stage, relative));
        if (!path.StartsWith(Path.GetFullPath(Stage) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Invalid rotation member.");
        var contents = File.ReadAllBytes(path);
        if (Digest(contents) != hash) throw new InvalidDataException("A staged file failed its rotation checksum.");
        return contents;
    }

    private Pending ReadJournal() => JsonSerializer.Deserialize<Pending>(File.ReadAllBytes(Journal), Json)
        ?? throw new InvalidDataException("The rotation journal is empty.");

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static void AtomicWrite(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (!Directory.Exists(directory))
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private sealed record Pending(string OldFingerprint, string NewFingerprint, Dictionary<string, string> Files);
}
