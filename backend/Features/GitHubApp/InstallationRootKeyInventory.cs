using AgentStudio.Secrets;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.RootKeys;

namespace AgentStudio.GitHubApp;

internal static class InstallationRootKeyInventory
{
    internal static IReadOnlyList<CredentialInventoryItemDto> Read(IServiceProvider services,
        IConfiguration configuration, RootKeyStatusDto? attempt)
    {
        var source = services.GetRequiredService<IKeyEncryptionKeySource>();
        var secrets = RootKeyMetadata.Inspect(RootKeyStatusDto.Secrets,
            source is ConfiguredKeyEncryptionKeySource configured ? configured.Location : source.Describe(),
            () =>
            {
                try { return source.Load(createIfMissing: false).Id; }
                catch (SecretKeyUnavailableException ex) { throw new InvalidOperationException("Secret store key is unavailable.", ex); }
            }, ConfiguredKeyEncryptionKeySource.Metadata(configuration));
        var backupPath = BackupOptions.From(configuration).KeyFile;
        var backup = RootKeyMetadata.Inspect(RootKeyStatusDto.Backup,
            "File: " + (backupPath ?? "Backup:KeyFile"), () =>
            {
                try { return BackupKey.Load(backupPath ?? "").Id; }
                catch (Exception ex) when (ex is BackupException or SecretKeyUnavailableException)
                {
                    throw new InvalidOperationException("Backup key is unavailable.", ex);
                }
            }, StudioRootKeyCommand.BackupMetadata(configuration));
        var attemptKey = attempt ?? new(RootKeyStatusDto.Attempts, "File: TaskServer:AttemptCredentialWrappingKeyFile", null);
        if (attemptKey.Fingerprint is { } fingerprint)
            attemptKey = attemptKey with { EscrowConfirmedAt = AttemptMetadata(configuration).Confirmation(fingerprint, attemptKey.GenerationAt) };
        return
        [
            Item(secrets, "Secret store key", "studio-host"),
            Item(attemptKey, "Task Server attempt wrapping key", "task-server"),
            Item(backup, "Backup key", "studio-host"),
        ];
    }

    internal static RootKeyMetadata Metadata(IConfiguration configuration, string id) => id switch
    {
        RootKeyStatusDto.Secrets => ConfiguredKeyEncryptionKeySource.Metadata(configuration),
        RootKeyStatusDto.Backup => StudioRootKeyCommand.BackupMetadata(configuration),
        _ => AttemptMetadata(configuration),
    };

    private static RootKeyMetadata AttemptMetadata(IConfiguration configuration) =>
        new(Path.Combine(SecretStorePaths.SecurityRoot(configuration), "attempt-key-escrow.json"));

    private static CredentialInventoryItemDto Item(RootKeyStatusDto key, string label, string host) =>
        new("root-key:" + key.Id, "service", host, "installation_root_key", label, [],
            null, null, null, null,
            key.Fingerprint is null ? "missing" : key.EscrowConfirmedAt is null ? "unconfirmed" : "ok",
            true, key.Fingerprint is null ? "The configured key is unavailable."
                : key.EscrowConfirmedAt is null ? "Confirm an off-host copy using its fingerprint."
                : "Owner confirmed an off-host copy.",
            [], RootKey: key);
}

public sealed record RootKeyEscrowConfirmation(string Fingerprint);
