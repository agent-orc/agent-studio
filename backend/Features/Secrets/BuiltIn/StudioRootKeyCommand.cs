using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.RootKeys;

namespace AgentStudio.Secrets;

internal static class StudioRootKeyCommand
{
    internal const string Flag = "--root-key";

    internal static int Run(IConfiguration configuration, string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            switch (args)
            {
                case ["fingerprint", RootKeyStatusDto.Secrets, var file]:
                    output.WriteLine(ConfiguredKeyEncryptionKeySource.LoadFile(file).Id);
                    break;
                case ["fingerprint", RootKeyStatusDto.Backup, var file]:
                    output.WriteLine(BackupKey.Load(file).Id);
                    break;
                case ["prepare", var candidate, var expected]:
                    Prepare(configuration, candidate, expected);
                    output.WriteLine("Replacement verified. Configure it as the active key, then finish the rotation.");
                    break;
                case ["finish", var expected]:
                    Finish(configuration, expected, DateTimeOffset.UtcNow);
                    output.WriteLine("Secret store key rotation complete.");
                    break;
                case ["record-backup", var expected]:
                    using (RootKeyRotation.Lock(SecretStorePaths.SecurityRoot(configuration)))
                    {
                        var key = BackupKey.Load(BackupOptions.From(configuration).KeyFile
                            ?? throw new InvalidOperationException("Set Backup:KeyFile before recording the replacement."));
                        RequireFingerprint(expected, key.Id);
                        BackupMetadata(configuration).RecordGeneration(key.Id, DateTimeOffset.UtcNow);
                    }
                    output.WriteLine("Backup key generation recorded.");
                    break;
                default:
                    error.WriteLine("Usage: --root-key fingerprint <secret-store|backup> <file> | prepare <new-key-file> <fingerprint> | finish <fingerprint> | record-backup <fingerprint>");
                    return 2;
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or SecretKeyUnavailableException or SecretIntegrityException or BackupException or FormatException
            or System.Text.Json.JsonException or InvalidDataException)
        {
            // Only exceptions constructed here carry operator-facing text. Library errors can carry file contents.
            error.WriteLine(ex is InvalidOperationException or SecretKeyUnavailableException or BackupException
                ? ex.Message
                : $"Root key operation refused ({ex.GetType().Name}). Check the protected files and stop all store writers before retrying.");
            return 1;
        }
    }

    internal static RootKeyMetadata BackupMetadata(IConfiguration configuration) =>
        new(Path.Combine(SecretStorePaths.SecurityRoot(configuration), "backup-key-metadata.json"));

    internal static void Prepare(IConfiguration configuration, string candidate, string expected, Action? checkpoint = null,
        ConfiguredKeyEncryptionKeySource? source = null)
    {
        var root = SecretStorePaths.SecurityRoot(configuration);
        OwnerOnlyAccess.CreateDirectory(root);
        using var lease = RootKeyRotation.Lock(root);
        source ??= new(configuration);
        var replacement = source.LoadCandidate(candidate);
        RequireFingerprint(expected, replacement.Id);
        var current = source.Load(createIfMissing: false);
        var store = new BuiltInSecretStore(configuration, source);
        store.Rotation.Prepare(current.Id, replacement.Id,
            store.RotationFiles(current).Concat(AccessSecurityStore.TotpRotationFiles(root)),
            path => IsAccessState(root, path) ? AccessSecurityStore.RewrapTotpFile(path, current, replacement)
                : store.RewrapFile(path, current, replacement),
            (path, bytes) => Verify(root, path, bytes, replacement), checkpoint);
    }

    internal static void Finish(IConfiguration configuration, string expected, DateTimeOffset now, Action? checkpoint = null,
        ConfiguredKeyEncryptionKeySource? source = null)
    {
        var root = SecretStorePaths.SecurityRoot(configuration);
        OwnerOnlyAccess.CreateDirectory(root);
        using var lease = RootKeyRotation.Lock(root);
        source ??= new(configuration);
        var current = source.Load(createIfMissing: false);
        RequireFingerprint(expected, current.Id);
        new RootKeyRotation(root).Finish(current.Id, ConfiguredKeyEncryptionKeySource.Metadata(configuration), now,
            (path, bytes) => Verify(root, path, bytes, current), checkpoint);
    }

    private static void RequireFingerprint(string expected, string actual)
    {
        if (!RootKeyRotation.Matches(expected, actual))
            throw new InvalidOperationException("The key file or environment key has a different fingerprint.");
    }

    private static bool IsAccessState(string root, string path) =>
        Path.GetDirectoryName(Path.GetFullPath(path)) == Path.GetFullPath(root);

    private static void Verify(string root, string path, byte[] bytes, KeyEncryptionKey key)
    {
        if (IsAccessState(root, path)) AccessSecurityStore.VerifyTotpFile(bytes, key);
        else BuiltInSecretStore.VerifyFile(path, bytes, key);
    }
}
